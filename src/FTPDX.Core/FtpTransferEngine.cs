using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Threading;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using System.Threading.Tasks;
using FluentFTP;
using FluentFTP.Exceptions;

namespace FTPDX;

public sealed record AutoFtpPlaintextFallbackPromptInfo(
    string Host,
    int Port,
    string User,
    string LastEncryptedMethod,
    string EncryptedFailureReason);

public record FtpConnectionInfo(
    string Host,
    int Port,
    string User,
    string Password,
    EncryptionOption Encryption = EncryptionOption.Auto,
    bool AllowInvalidCert = false,
    string SftpPrivateKeyPath = "",
    string WebDavBasePath = "/",
    string S3Bucket = "",
    string S3Region = "ap-northeast-1",
    bool S3ForcePathStyle = false,
    bool S3UseHttp = false,
    string S3SessionToken = "");

public record RemoteSelectionTarget(
    string FullName,
    string Name,
    bool IsDirectory,
    long Size,
    bool IsSymlink = false,
    int? KnownSpecialBits = null,
    int? KnownBasicMode = null);

public sealed class RemoteSymlinkSkippedException : Exception
{
    public string RemotePath { get; }
    public RemoteSymlinkSkippedException(string remotePath)
        : base($"シンボリックリンクのためパーミッション変更をスキップしました: {remotePath}")
    {
        RemotePath = remotePath;
    }
}

/// <summary>
/// P2-04 (v1.1.32): CHMOD 変更コマンドをサーバーへ送信する「前」の検証段階で中断されたことを表す例外。
/// </summary>
internal sealed class RemoteChmodCanceledBeforeDispatchException : OperationCanceledException
{
    public string RemotePath { get; }
    public RemoteChmodCanceledBeforeDispatchException(string remotePath, Exception? inner = null)
        : base($"送信前に中断されました: {remotePath}", inner)
    {
        RemotePath = remotePath;
    }
}

/// <summary>
/// P2-04 (v1.1.32): CHMOD 変更コマンドの送信開始後・応答確定前に中断され、サーバー側の適用結果が未確認であることを表す例外。
/// </summary>
internal sealed class RemoteChmodDispatchUncertainException : OperationCanceledException
{
    public string RemotePath { get; }
    public RemoteChmodDispatchUncertainException(string remotePath, Exception? inner = null)
        : base($"変更要求送信後の応答待ち中に中断されたため結果未確認です: {remotePath}", inner)
    {
        RemotePath = remotePath;
    }
}

public readonly record struct RemotePermissions(int Owner, int Group, int Others, int Special = 0)
{
    public bool SetUid => (Special & 4) != 0;
    public bool SetGid => (Special & 2) != 0;
    public bool StickyBit => (Special & 1) != 0;
    public bool OwnerRead => (Owner & 4) != 0;
    public bool OwnerWrite => (Owner & 2) != 0;
    public bool OwnerExecute => (Owner & 1) != 0;
    public bool GroupRead => (Group & 4) != 0;
    public bool GroupWrite => (Group & 2) != 0;
    public bool GroupExecute => (Group & 1) != 0;
    public bool OthersRead => (Others & 4) != 0;
    public bool OthersWrite => (Others & 2) != 0;
    public bool OthersExecute => (Others & 1) != 0;

    public int DecimalOctalMode => Special * 1000 + Owner * 100 + Group * 10 + Others;
    public string OctalText => Special > 0 ? $"{Special}{Owner}{Group}{Others}" : $"{Owner}{Group}{Others}";
    public string FourDigitOctalText => $"{Special}{Owner}{Group}{Others}";
    public string BasicOctalText => $"{Owner}{Group}{Others}";
    public string SymbolicText => RemotePermissionHelper.FormatSymbolic(Owner, Group, Others, Special);
    public string FormatDisplay() => $"{OctalText} ({SymbolicText})";

    public static RemotePermissions FromFlags(
        bool ownerRead, bool ownerWrite, bool ownerExecute,
        bool groupRead, bool groupWrite, bool groupExecute,
        bool othersRead, bool othersWrite, bool othersExecute,
        bool setUid = false, bool setGid = false, bool stickyBit = false)
        => new(
            (ownerRead ? 4 : 0) | (ownerWrite ? 2 : 0) | (ownerExecute ? 1 : 0),
            (groupRead ? 4 : 0) | (groupWrite ? 2 : 0) | (groupExecute ? 1 : 0),
            (othersRead ? 4 : 0) | (othersWrite ? 2 : 0) | (othersExecute ? 1 : 0),
            (setUid ? 4 : 0) | (setGid ? 2 : 0) | (stickyBit ? 1 : 0));
}

public sealed class RemoteTargetKindMismatchException : InvalidOperationException
{
    public string RemotePath { get; }
    public bool ExpectedIsDirectory { get; }
    public bool ActualIsDirectory { get; }

    public RemoteTargetKindMismatchException(string remotePath, bool expectedIsDirectory, bool actualIsDirectory)
        : base(RemotePermissionHelper.FormatTargetKindMismatchReason(expectedIsDirectory, actualIsDirectory))
    {
        RemotePath = remotePath;
        ExpectedIsDirectory = expectedIsDirectory;
        ActualIsDirectory = actualIsDirectory;
    }
}

public enum ChmodConfirmError
{
    None,
    InvalidMode,
    SpecialBitsConflict
}

/// <summary>
/// P1-01 (v1.1.35): WinForms / Avalonia 両 CHMOD ダイアログの入力書式・確定判定を共通化するヘルパー。
/// 「特殊権限も変更する」がオフの間は必ず 3 桁 (BasicOctalText) のみを編集欄へ表示し、
/// 4 桁が残ったまま意図せず ApplySpecialBits=true になる一括上書き事故を防止する。
/// </summary>
public static class ChmodDialogInputHelper
{
    public static string FormatEditorText(RemotePermissions perms, bool changeSpecialBits)
        => changeSpecialBits ? perms.FourDigitOctalText : perms.BasicOctalText;

    public static string FormatPreviewSymbolic(RemotePermissions perms, bool changeSpecialBits)
        => changeSpecialBits
            ? perms.SymbolicText
            : RemotePermissionHelper.FormatSymbolic(perms.Owner, perms.Group, perms.Others, 0);

    public static bool TryConfirmSelection(
        string? modeText,
        bool changeSpecialBitsChecked,
        bool setUidChecked,
        bool setGidChecked,
        bool stickyChecked,
        out RemotePermissions confirmedPerms,
        out bool applySpecialBits,
        out ChmodConfirmError error)
    {
        confirmedPerms = default;
        applySpecialBits = false;
        error = ChmodConfirmError.None;

        if (!RemotePermissionHelper.TryParseOctalMode(modeText, out var parsed, out bool hasExplicitSpecial))
        {
            error = ChmodConfirmError.InvalidMode;
            return false;
        }

        // チェックがオフなのに 4 桁が残っている矛盾状態は、暗黙に上書きへ切り替えずエラーとして確定を止める
        if (!changeSpecialBitsChecked && hasExplicitSpecial)
        {
            error = ChmodConfirmError.SpecialBitsConflict;
            return false;
        }

        if (changeSpecialBitsChecked)
        {
            applySpecialBits = true;
            int special = hasExplicitSpecial
                ? parsed.Special
                : ((setUidChecked ? 4 : 0) | (setGidChecked ? 2 : 0) | (stickyChecked ? 1 : 0));
            confirmedPerms = new RemotePermissions(parsed.Owner, parsed.Group, parsed.Others, special);
            return true;
        }

        applySpecialBits = false;
        confirmedPerms = new RemotePermissions(parsed.Owner, parsed.Group, parsed.Others, 0);
        return true;
    }

    public sealed record ChmodInitialDialogState(
        RemotePermissions? InitialPermissions,
        string InitialEditorText,
        string CurrentPermissionsLabel,
        bool RequiresExplicitInput);

    /// <summary>
    /// P2-05 (v1.1.36): 単一／複数選択時の CHMOD ダイアログ初期状態を算出する。
    /// ・複数選択時は全対象の基本 3 桁権限が一致する場合のみ共通値を初期表示し、
    ///   混在または不明時は一律 644 にせず空欄にして明示入力を必須化する。
    /// </summary>
    public static ChmodInitialDialogState ResolveInitialDialogState(
        IReadOnlyList<FtpListItem?> actionableItems,
        RemotePermissions? probedSinglePermissions = null)
    {
        if (actionableItems == null || actionableItems.Count == 0)
        {
            return new ChmodInitialDialogState(null, "", LocalizationManager.T("chmod.unknown_enter_explicit"), true);
        }

        if (actionableItems.Count == 1)
        {
            var single = actionableItems[0];
            if (probedSinglePermissions.HasValue)
            {
                var p = probedSinglePermissions.Value;
                return new ChmodInitialDialogState(
                    p,
                    FormatEditorText(p, changeSpecialBits: false),
                    p.FormatDisplay(),
                    false);
            }
            if (RemotePermissionHelper.TryExtractFromFtpListItem(single, out var parsedSingle))
            {
                return new ChmodInitialDialogState(
                    parsedSingle,
                    FormatEditorText(parsedSingle, changeSpecialBits: false),
                    parsedSingle.FormatDisplay(),
                    false);
            }
            // P2-03 (v1.2.1): 単一選択でも属性が不明な場合は 755 / 644 を勝手に初期入力せず、
            // 数値欄を空欄にして利用者が明示選択（入力またはプリセット）した値のみを確定可能にする。
            return new ChmodInitialDialogState(
                null,
                "",
                LocalizationManager.T("chmod.unknown_enter_explicit"),
                true);
        }

        RemotePermissions? first = null;
        bool allKnown = true;
        bool sameBasic = true;
        bool sameSpecial = true;

        foreach (var item in actionableItems)
        {
            if (!RemotePermissionHelper.TryExtractFromFtpListItem(item, out var cur))
            {
                allKnown = false;
                break;
            }
            if (!first.HasValue)
            {
                first = cur;
            }
            else
            {
                if (cur.Owner != first.Value.Owner || cur.Group != first.Value.Group || cur.Others != first.Value.Others)
                {
                    sameBasic = false;
                    break;
                }
                if (cur.Special != first.Value.Special)
                {
                    sameSpecial = false;
                }
            }
        }

        if (allKnown && first.HasValue && sameBasic)
        {
            var common = sameSpecial
                ? first.Value
                : new RemotePermissions(first.Value.Owner, first.Value.Group, first.Value.Others, 0);
            string label = sameSpecial
                ? common.FormatDisplay()
                : LocalizationManager.T("chmod.common_basic_mixed_special", common.BasicOctalText);
            return new ChmodInitialDialogState(common, common.BasicOctalText, label, false);
        }

        return new ChmodInitialDialogState(
            null,
            "",
            LocalizationManager.T("chmod.mixed_or_unknown"),
            true);
    }

    /// <summary>
    /// P2-05 (v1.1.36): フォルダへ適用されるパーミッションが全区分の実行／検索権限 (x) を失うかを判定する。
    /// </summary>
    public static bool RemovesAllDirectorySearchBits(
        RemotePermissions perms,
        bool targetsIncludeDirectory,
        bool recursive,
        bool applyToDirectories)
    {
        if (!targetsIncludeDirectory) return false;
        if (recursive && !applyToDirectories) return false;
        return !perms.OwnerExecute && !perms.GroupExecute && !perms.OthersExecute;
    }
}

public sealed record RemoteChmodResult(
    int SucceededCount,
    int FailedCount,
    int SkippedSymlinkCount,
    List<string> Errors,
    bool IsCanceled = false,
    int UnprocessedCount = 0,
    int UncertainCount = 0,
    List<string>? UncertainPaths = null,
    int UnscannedDirectoryCount = 0,
    List<string>? Warnings = null);

/// <summary>
/// v1.1.27 / v1.1.29: サーバー側ファイルの UNIX パーミッション (000〜777 / 特殊権限付き 0000〜7777) の解析・書式化・妥当性検証を担う共通ヘルパー。
/// </summary>
public static class RemotePermissionHelper
{
    public static string FormatSymbolic(int owner, int group, int others, int special = 0)
    {
        Span<char> buf = stackalloc char[9];
        bool suid = (special & 4) != 0;
        bool sgid = (special & 2) != 0;
        bool sticky = (special & 1) != 0;

        buf[0] = (owner & 4) != 0 ? 'r' : '-';
        buf[1] = (owner & 2) != 0 ? 'w' : '-';
        buf[2] = (owner & 1) != 0 ? (suid ? 's' : 'x') : (suid ? 'S' : '-');

        buf[3] = (group & 4) != 0 ? 'r' : '-';
        buf[4] = (group & 2) != 0 ? 'w' : '-';
        buf[5] = (group & 1) != 0 ? (sgid ? 's' : 'x') : (sgid ? 'S' : '-');

        buf[6] = (others & 4) != 0 ? 'r' : '-';
        buf[7] = (others & 2) != 0 ? 'w' : '-';
        buf[8] = (others & 1) != 0 ? (sticky ? 't' : 'x') : (sticky ? 'T' : '-');

        return new string(buf);
    }

    public static bool TryFromDecimalOctal(int decimalOctalMode, out RemotePermissions permissions)
    {
        permissions = default;
        if (decimalOctalMode < 0 || decimalOctalMode > 7777) return false;
        int special = decimalOctalMode / 1000;
        int owner = (decimalOctalMode / 100) % 10;
        int group = (decimalOctalMode / 10) % 10;
        int others = decimalOctalMode % 10;
        if (special > 7 || owner > 7 || group > 7 || others > 7) return false;
        permissions = new RemotePermissions(owner, group, others, special);
        return true;
    }

    /// <summary>
    /// "755", "644" 等の 3 桁 8 進数、または "1777", "4755", "0755" 等の 4 桁 8 進数（特殊権限含む）を厳密解析する。
    /// </summary>
    public static bool TryParseOctalMode(string? input, out RemotePermissions permissions)
        => TryParseOctalMode(input, out permissions, out _);

    public static bool TryParseOctalMode(string? input, out RemotePermissions permissions, out bool hasExplicitSpecialDigit)
    {
        permissions = default;
        hasExplicitSpecialDigit = false;
        if (string.IsNullOrWhiteSpace(input)) return false;
        string s = input.Trim();
        if (s.Length == 3)
        {
            if (s[0] < '0' || s[0] > '7' || s[1] < '0' || s[1] > '7' || s[2] < '0' || s[2] > '7')
            {
                return false;
            }
            permissions = new RemotePermissions(s[0] - '0', s[1] - '0', s[2] - '0', 0);
            return true;
        }
        if (s.Length == 4)
        {
            if (s[0] < '0' || s[0] > '7' || s[1] < '0' || s[1] > '7' || s[2] < '0' || s[2] > '7' || s[3] < '0' || s[3] > '7')
            {
                return false;
            }
            hasExplicitSpecialDigit = true;
            permissions = new RemotePermissions(s[1] - '0', s[2] - '0', s[3] - '0', s[0] - '0');
            return true;
        }
        return false;
    }

    /// <summary>
    /// "rwxr-xr-x", "-rw-r--r--", "drwxrwxrwt", "rwsr-sr-t" 等のシンボリック権限表記（特殊権限含む）を解析する。
    /// </summary>
    public static bool TryParseSymbolicMode(string? raw, out RemotePermissions permissions)
    {
        permissions = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();
        if (s.Length == 10 && s[0] is '-' or 'd' or 'l' or 'c' or 'b' or 'p' or 's')
        {
            s = s[1..];
        }
        if (s.Length < 9) return false;
        if (s.Length > 9) s = s[..9];

        static bool TryParseTriad(ReadOnlySpan<char> t, char specialLower, char specialUpper, out int bits, out bool hasSpecial)
        {
            bits = 0;
            hasSpecial = false;
            if (t[0] == 'r') bits |= 4;
            else if (t[0] != '-') return false;

            if (t[1] == 'w') bits |= 2;
            else if (t[1] != '-') return false;

            if (t[2] == 'x')
            {
                bits |= 1;
            }
            else if (t[2] == specialLower)
            {
                bits |= 1;
                hasSpecial = true;
            }
            else if (t[2] == specialUpper)
            {
                hasSpecial = true;
            }
            else if (t[2] != '-')
            {
                return false;
            }

            return true;
        }

        var span = s.AsSpan();
        if (!TryParseTriad(span.Slice(0, 3), 's', 'S', out int o, out bool suid) ||
            !TryParseTriad(span.Slice(3, 3), 's', 'S', out int g, out bool sgid) ||
            !TryParseTriad(span.Slice(6, 3), 't', 'T', out int ot, out bool sticky))
        {
            return false;
        }

        int special = (suid ? 4 : 0) | (sgid ? 2 : 0) | (sticky ? 1 : 0);
        permissions = new RemotePermissions(o, g, ot, special);
        return true;
    }

    internal static bool TryExtractModeFromRawMlstLine(string? rawInput, out RemotePermissions permissions, out bool isFourDigitExplicit)
    {
        permissions = default;
        isFourDigitExplicit = false;
        if (string.IsNullOrWhiteSpace(rawInput)) return false;

        int idx = rawInput.IndexOf("UNIX.mode=", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return false;

        int valStart = idx + "UNIX.mode=".Length;
        int valEnd = rawInput.IndexOf(';', valStart);
        int spEnd = rawInput.IndexOf(' ', valStart);
        if (spEnd >= 0 && (valEnd < 0 || spEnd < valEnd)) valEnd = spEnd;
        string modeToken = (valEnd >= 0 ? rawInput[valStart..valEnd] : rawInput[valStart..]).Trim();

        if (TryParseOctalMode(modeToken, out permissions, out bool hasExplicitSpecial))
        {
            isFourDigitExplicit = hasExplicitSpecial;
            return true;
        }
        return false;
    }

    public static bool TryExtractFromFtpListItem(FtpListItem? item, out RemotePermissions permissions)
    {
        permissions = default;
        if (item == null) return false;

        if (TryParseSymbolicMode(item.RawPermissions, out permissions))
        {
            return true;
        }

        if (TryExtractModeFromRawMlstLine(item.Input, out permissions, out _))
        {
            return true;
        }

        // P2-04 (v1.1.36): FluentFTP の MachineListParser は基本 3 桁を Chmod に、特殊ビットを SpecialPermissions に分離格納するため必ず統合する
        int specialFromFlags =
            (item.SpecialPermissions.HasFlag(FtpSpecialPermissions.SetUserID) ? 4 : 0) |
            (item.SpecialPermissions.HasFlag(FtpSpecialPermissions.SetGroupID) ? 2 : 0) |
            (item.SpecialPermissions.HasFlag(FtpSpecialPermissions.Sticky) ? 1 : 0);

        if (item.Chmod > 0 || specialFromFlags > 0)
        {
            int low3 = item.Chmod % 1000;
            int highSpecial = (item.Chmod / 1000) % 10;
            int effectiveSpecial = highSpecial > 0 ? highSpecial : specialFromFlags;
            if (TryFromDecimalOctal(effectiveSpecial * 1000 + low3, out permissions))
            {
                return true;
            }
        }

        return false;
    }

    public static string FormatListItemPermissions(FtpListItem? item)
        => TryExtractFromFtpListItem(item, out var perms) ? perms.FormatDisplay() : "";

    public static int GetSortKey(FtpListItem? item)
        => TryExtractFromFtpListItem(item, out var perms) ? perms.DecimalOctalMode : -1;

    /// <summary>
    /// P2-05 (v1.1.29): 通常の 9 ビットのみ変更する場合は対象固有の既存特殊ビット (SetUID/SetGID/Sticky) を保持し、
    /// 明示変更時 (applySpecialBits == true) のみ指定された特殊ビットを適用する。
    /// </summary>
    public static RemotePermissions ResolveEffectivePermissions(
        RemotePermissions requested,
        int existingSpecialBits,
        bool applySpecialBits)
    {
        int effectiveSpecial = applySpecialBits
            ? Math.Clamp(requested.Special, 0, 7)
            : Math.Clamp(existingSpecialBits, 0, 7);
        return new RemotePermissions(requested.Owner, requested.Group, requested.Others, effectiveSpecial);
    }

    /// <summary>
    /// P2-02 (v1.1.30): FTP の SITE CHMOD へ渡すモード文字列を厳密に決定する。
    /// ・applySpecialBits == true: 指定された 4 桁モード (0000〜7777) をそのまま使用。
    /// ・applySpecialBits == false（既存特殊ビット保持）:
    ///   サーバーから最新の特殊ビットを取得できた場合のみ、その特殊ビットを保持したモードを返す。
    ///   特殊ビットが不明 (null) のまま 0 扱いすると sticky bit 等が消失する恐れがあるため、安全に例外送出して中止する。
    /// </summary>
    public static string ResolveFtpSiteChmodModeArg(
        RemotePermissions requested,
        bool applySpecialBits,
        int? resolvedExistingSpecialBits,
        string remotePath)
    {
        if (applySpecialBits)
        {
            return requested.FourDigitOctalText;
        }
        if (!resolvedExistingSpecialBits.HasValue)
        {
            throw new InvalidOperationException(
                $"対象 ({remotePath}) の現在の特殊権限 (SetUID / SetGID / Sticky Bit) をサーバーから取得できないため、既存特殊権限の消失を防ぐ目的で変更を中止しました。" +
                "特殊権限を含めて変更する場合は、CHMOD 画面で「特殊権限も変更する」をチェックして 4 桁（例: 0755 / 1777）で明示指定してください。");
        }
        var effective = ResolveEffectivePermissions(requested, resolvedExistingSpecialBits.Value, applySpecialBits: false);
        return effective.Special > 0 ? effective.FourDigitOctalText : effective.BasicOctalText;
    }

    /// <summary>
    /// P3-02 (v1.1.35): 種別不一致エラーの理由文を現在の表示言語 (JA/EN) で生成する（パス重複を防ぐためパス自体は含めない）。
    /// </summary>
    public static string FormatTargetKindMismatchReason(bool expectedIsDirectory, bool actualIsDirectory)
    {
        string expectedLabel = LocalizationManager.T(expectedIsDirectory ? "type.folder" : "type.file");
        string actualLabel = LocalizationManager.T(actualIsDirectory ? "type.folder" : "type.file");
        return LocalizationManager.T("chmod.err_type_mismatch", expectedLabel, actualLabel);
    }

    /// <summary>
    /// P2-02 (v1.1.34) / P3-02 (v1.1.35): 更新直前にサーバーから確認した実種別 (ファイル / フォルダ) が、
    /// 選択・適用範囲の期待種別と一致するかを検証する共通ヘルパー。
    /// </summary>
    public static string? BuildTargetKindMismatchMessage(string remotePath, bool? expectedIsDirectory, bool actualIsDirectory)
    {
        if (!expectedIsDirectory.HasValue || expectedIsDirectory.Value == actualIsDirectory)
        {
            return null;
        }
        return FormatTargetKindMismatchReason(expectedIsDirectory.Value, actualIsDirectory);
    }
}

public record LocalSelectionTarget(string LocalPath, bool IsDirectory, bool IsTypeUnknown = false);

public record ResolvedUnknownLocalTargetInfo(string LocalPath, bool IsDirectory, int FileCount, long TotalBytes, int ScanErrorCount = 0);

public enum TransferJobKind
{
    FileTransfer,
    DirectoryScan,
    MissingLocalPath,
    UnsupportedRemoteEntry,
    UploadConflict
}

public record TransferJob(
    string RemotePath,
    string LocalPath,
    long Size,
    bool IsUpload,
    TransferJobKind Kind = TransferJobKind.FileTransfer,
    string LocalBaseDir = "",
    string FilterFoldersCsv = "",
    bool InsideTargetFolder = false,
    bool IsCollisionAlias = false,
    bool RequireNonOverwriteOnRetry = false);

public record FailedTransferItem(
    TransferJob Job,
    string ErrorMessage,
    DateTime FailedAt,
    string SiteKey = "",
    string Host = "",
    int Port = 0,
    string User = "",
    string SessionId = "",
    bool IsCanceledIncomplete = false);

public enum RemoteFileExistence
{
    Exists,
    NotFound,
    Unknown,
    DirectoryConflict
}

public record BackupFileSnapshot(
    string RemotePath,
    bool RemoteExisted,
    long RemoteSize,
    DateTime RemoteModifiedUtc,
    string BackupLocalPath,
    string RelativeBackupPath,
    string Sha256,
    bool RenamedForWindows,
    bool WasRebackedUpBeforeUpload = false);

public enum RemoteOldFileArchiveMode
{
    Off = 0,
    RenameInPlace = 1,
    MoveToTrashDir = 2
}

public record RemoteOldFileArchiveConfig(
    RemoteOldFileArchiveMode Mode,
    string TrashDirectory = "/.ftpdx_trash",
    string? BatchTimestampTag = null)
{
    public bool Enabled => Mode != RemoteOldFileArchiveMode.Off;
}

public record UploadBackupConfig(
    string RootDirectory,
    string SiteLabel,
    bool AbortOnBackupFailure = true);

/// <summary>
/// P2-01 / P2-02 (v1.2.15): アップロード完了後の PC 側バックアップ最終整合検証の終了状態。
/// 正常完了・並行更新による再検証保留・読み込み失敗・排他ロック失敗・キャンセル中断・検証未完了を明確に区別する。
/// </summary>
public enum BackupReconciliationStatus
{
    NotRun = 0,
    Verified = 1,
    DeferredConcurrentUpdate = 2,
    ManifestReadFailed = 3,
    LockFailed = 4,
    Canceled = 5,
    Incomplete = 6,
    ManifestMissing = 7,
    BackupIntegrityFailed = 8,
    ManifestIncomplete = 9,
    ManifestMismatch = 10
}

public record UploadBackupSummary(
    bool Enabled,
    string SnapshotDirectory,
    int CheckedCount,
    int BackedUpCount,
    int NewFileCount,
    int FailedCount,
    long TotalBytes,
    bool WasCanceled,
    bool AuthFailed,
    bool AbortedUpload,
    string? AbortReason,
    ConcurrentDictionary<string, BackupFileSnapshot>? Snapshots = null,
    string ManifestPath = "",
    string FilesDirectory = "",
    object? ManifestSyncRoot = null,
    HashSet<string>? UsedBackupLocalPaths = null,
    RemoteDirectoryLocalPathMapper? DirectoryMapper = null,
    BackupReconciliationStatus ReconciliationStatus = BackupReconciliationStatus.NotRun,
    string? ReconciliationNote = null,
    int CorruptedOrMissingCount = 0,
    int MissingManifestEntryCount = 0,
    int MismatchedManifestEntryCount = 0,
    bool SecurityRejected = false,
    int UnexpectedWorkerExceptionCount = 0,
    TransferPerformanceReport? PerformanceReport = null);

public record TransferResult(
    int Completed,
    int Skipped,
    int Failed,
    bool WasCanceled,
    bool AuthFailed,
    List<FailedTransferItem> Failures,
    UploadBackupSummary? BackupSummary = null,
    int CanceledCount = 0,
    int ScanErrorCount = 0,
    List<FailedTransferItem>? CanceledItems = null,
    bool SecurityRejected = false,
    string? FatalAbortReason = null,
    int UnexpectedWorkerExceptionCount = 0,
    TransferPerformanceReport? PerformanceReport = null);

public record PreviewTopEntry(
    string TopName,
    bool IsDirectory,
    int FileCount,
    int SkipCount,
    long TotalBytes,
    string SourcePath,
    string DestPath,
    List<string> MatchedFilterFolders);

public record TransferPreviewResult(
    bool IsUpload,
    string DestinationRoot,
    string FilterSummary,
    List<PreviewTopEntry> TopEntries,
    List<TransferJob> Jobs,
    int TotalFiles,
    int SkipCount,
    long TotalBytes,
    bool WasCanceled,
    int ScanErrorCount = 0,
    List<FailedTransferItem>? ScanErrors = null,
    string ResourceKey = "",
    int HiddenFileCount = 0);

internal sealed class SyncProgress<T> : IProgress<T>
{
    private readonly Action<T> _handler;
    private volatile bool _completed;

    public SyncProgress(Action<T> handler) => _handler = handler;

    public void Complete() => _completed = true;

    public void Report(T value)
    {
        if (!_completed) _handler(value);
    }
}

public enum UploadOverwriteDecision
{
    OverwriteOnce,
    OverwriteAlways,
    SkipOnce,
    SkipAll,
    CancelTransfer
}

/// <summary>
/// P2-02 (v1.2.8): リモートファイルのメタデータ（サイズ・更新日時・SHA-256）取得結果の 4 状態。
/// サーバー非対応 (Unsupported) と一時的通信障害 (TransientError) および原因不明 (Unknown) を厳密区別する。
/// </summary>
public enum RemoteMetadataProbeStatus
{
    Succeeded = 0,
    Unsupported = 1,
    TransientError = 2,
    Unknown = 3
}

internal sealed record RemoteOverwriteMetadataSnapshot(
    long Size,
    RemoteMetadataProbeStatus SizeStatus,
    DateTime ModifiedUtc,
    RemoteMetadataProbeStatus ModifiedStatus,
    string? Sha256,
    RemoteMetadataProbeStatus Sha256Status)
{
    public bool HasAnyMetadata =>
        SizeStatus == RemoteMetadataProbeStatus.Succeeded ||
        ModifiedStatus == RemoteMetadataProbeStatus.Succeeded ||
        Sha256Status == RemoteMetadataProbeStatus.Succeeded;

    public bool IsConfirmedMetadataUnsupported =>
        !HasAnyMetadata &&
        SizeStatus == RemoteMetadataProbeStatus.Unsupported &&
        ModifiedStatus == RemoteMetadataProbeStatus.Unsupported &&
        Sha256Status == RemoteMetadataProbeStatus.Unsupported;

    public bool HasTransientError =>
        SizeStatus == RemoteMetadataProbeStatus.TransientError ||
        ModifiedStatus == RemoteMetadataProbeStatus.TransientError ||
        Sha256Status == RemoteMetadataProbeStatus.TransientError;
}

/// <summary>
/// P1-02 (v1.2.8): 自動復旧時のサーバー旧版からの PC バックアップ再取得結果の 3 状態。
/// </summary>
internal enum LocalBackupRecoveryStatus
{
    MatchedOriginal = 0,
    PreservedDifferentVersion = 1,
    Failed = 2
}

internal sealed record LocalBackupRecoveryResult(
    LocalBackupRecoveryStatus Status,
    string PreservedLocalPath = "",
    string ActualSha256 = "",
    long ActualSize = -1,
    string Detail = "");

public record UploadOverwritePromptInfo(
    string RemotePath,
    string LocalPath,
    long LocalSize,
    DateTime LocalModified,
    long RemoteSize,
    DateTime RemoteModified,
    bool MetadataUnavailableWarning = false);

public sealed class UploadOverwritePolicy
{
    private volatile bool _alwaysOverwrite;

    public bool AlwaysOverwrite
    {
        get => _alwaysOverwrite;
        set => _alwaysOverwrite = value;
    }

    public Func<UploadOverwritePromptInfo, Task<UploadOverwriteDecision>>? ConfirmOverwriteAsync { get; init; }
    public Action? OnAlwaysOverwriteEnabled { get; init; }

    public UploadOverwritePolicy(bool alwaysOverwrite)
    {
        _alwaysOverwrite = alwaysOverwrite;
    }
}

/// <summary>
/// P2-09: 再帰探索中に再接続で FTP クライアントを差し替えた場合でも、
/// キャンセルや例外発生時に最新の接続インスタンスを確実に破棄するための共有ホルダー。
/// </summary>
internal sealed class DisposableConnectionHolder<T> : IAsyncDisposable where T : class, IAsyncDisposable
{
    public T? Current { get; set; }

    public async Task ReplaceAsync(T? next)
    {
        var old = Current;
        Current = next;
        if (old != null && !ReferenceEquals(old, next))
        {
            try { await old.DisposeAsync(); } catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        var cur = Current;
        Current = null;
        if (cur != null)
        {
            try { await cur.DisposeAsync(); } catch { }
        }
    }
}

/// <summary>
/// P1-01 / P1-02: 変更系 FTP 操作（削除・改名・フォルダ作成）を無条件再実行せず、
/// 通信異常時は再接続のうえ実状態を3状態検証して安全に成否／結果不明を判定する共通ヘルパー。
/// </summary>
internal enum FtpListingResponseCategory
{
    Unknown = 0,
    EmptyDirectory = 1,
    PathNotFound = 2,
    PermissionOrAccessDenied = 3,
    UnsupportedOrSyntax = 4,
    TransientOrServerError = 5
}

public enum RemoteDirectoryExistence
{
    DirectoryExists,
    FileConflict,
    NotFound,
    Unknown
}

/// <summary>
/// P1-01: ダウンロード済みローカルパスと元のリモートパス（ResourceKey|RemotePath）の対応を
/// プロセス間 Mutex 保護下で永続管理するマップ。
/// ・変換後ハッシュ名と通常ファイル名の一致、親フォルダの大文字小文字違い、複数プロセス同時保存による
///   別バッチ間の上書きおよび同一サイズ誤スキップを防止する。
/// </summary>
/// <summary>
/// P1-05: ネットワークドライブ(Z:\ 等)→UNC 実体パス(\\server\share\...)および Windows 8.3 短縮パスを
/// 可能な範囲で正規化し、同一実体への別表記による所有権保護突破を防ぐヘルパー。
/// </summary>
internal static class LocalPathCanonicalizer
{
    private const int NoError = 0;

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetGetConnection(string localName, StringBuilder remoteName, ref int length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetLongPathName(string lpszShortPath, StringBuilder lpszLongPath, int cchBuffer);

    private static readonly ConcurrentDictionary<char, bool> KnownFixedLocalDrives = new();
    internal static Func<string, string>? OverrideForTest { get; set; }

    /// <summary>
    /// P1-02: キャッシュ維持中の NAS 接続復帰等を低コストで検知するため、
    /// ネットワークドライブ・未接続ドライブ・8.3短縮パス・テスト用フック対象など再正規化の余地があるキーを判別する。
    /// 確定済みのローカル固定ドライブ(C:\ 等)上の通常パスは false を返し O(1) の高速経路を維持する。
    /// </summary>
    public static bool IsPotentiallyRecanonicalizableKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        if (OverrideForTest != null) return true;
        if (!OperatingSystem.IsWindows()) return false;
        if (key.Contains('~')) return true;

        if (key.Length >= 2 && char.IsLetter(key[0]) && key[1] == ':')
        {
            char driveLetter = char.ToUpperInvariant(key[0]);
            if (KnownFixedLocalDrives.ContainsKey(driveLetter)) return false;
            try
            {
                var di = new DriveInfo(key[..2]);
                if (di.DriveType == DriveType.Fixed)
                {
                    KnownFixedLocalDrives.TryAdd(driveLetter, true);
                    return false;
                }
            }
            catch { }
            return true; // ネットワークドライブまたはオフライン/未割当ドライブ
        }

        return false;
    }

    public static string CanonicalizeForOwnershipKey(string localPath)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(localPath));
        if (OverrideForTest != null)
        {
            return Path.TrimEndingDirectorySeparator(OverrideForTest(full));
        }

        if (OperatingSystem.IsWindows())
        {
            full = ExpandWindowsShortPathIfApplicable(full);
            full = ResolveMappedNetworkDriveToUnc(full);
        }

        return Path.TrimEndingDirectorySeparator(full);
    }

    private static string ResolveMappedNetworkDriveToUnc(string path)
    {
        try
        {
            if (path.Length < 2 || !char.IsLetter(path[0]) || path[1] != ':') return path;
            char driveLetter = char.ToUpperInvariant(path[0]);
            if (KnownFixedLocalDrives.ContainsKey(driveLetter)) return path;
            string driveName = path[..2];
            var di = new DriveInfo(driveName);
            if (di.DriveType == DriveType.Fixed)
            {
                KnownFixedLocalDrives.TryAdd(driveLetter, true);
                return path;
            }
            if (di.DriveType != DriveType.Network) return path;

            int capacity = 512;
            var sb = new StringBuilder(capacity);
            int res = WNetGetConnection(driveName, sb, ref capacity);
            if (res == 234 && capacity > 0) // ERROR_MORE_DATA
            {
                sb = new StringBuilder(capacity);
                res = WNetGetConnection(driveName, sb, ref capacity);
            }
            if (res == NoError && sb.Length > 0)
            {
                string uncRoot = sb.ToString().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string rest = path.Length > 2 ? path[2..] : "";
                return string.IsNullOrEmpty(rest) ? uncRoot : uncRoot + rest;
            }
        }
        catch { }
        return path;
    }

    private static string ExpandWindowsShortPathIfApplicable(string path)
    {
        try
        {
            if (!path.Contains('~')) return path;

            // 最長の既存親プレフィックスまで遡って GetLongPathNameW を適用し、未作成末尾セグメントを再結合する
            string probe = path;
            var tailSegments = new Stack<string>();
            while (!string.IsNullOrEmpty(probe) && !File.Exists(probe) && !Directory.Exists(probe))
            {
                string? parent = Path.GetDirectoryName(probe);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, probe, StringComparison.OrdinalIgnoreCase))
                {
                    return path;
                }
                tailSegments.Push(Path.GetFileName(probe));
                probe = parent;
            }

            if (string.IsNullOrEmpty(probe)) return path;

            int cap = Math.Max(512, probe.Length + 256);
            var sb = new StringBuilder(cap);
            int len = GetLongPathName(probe, sb, cap);
            if (len > cap)
            {
                sb = new StringBuilder(len + 1);
                len = GetLongPathName(probe, sb, sb.Capacity);
            }
            if (len <= 0) return path;

            string expanded = sb.ToString();
            while (tailSegments.Count > 0)
            {
                expanded = Path.Combine(expanded, tailSegments.Pop());
            }
            return expanded;
        }
        catch
        {
            return path;
        }
    }
}

internal sealed class DownloadOwnershipEntry
{
    public string SourceKey { get; set; } = "";
    public bool Confirmed { get; set; } = false;
    public string PreviousSourceKey { get; set; } = "";
}

internal sealed class DownloadOwnershipBaseDocument
{
    // P1-01: SchemaVersion=3 へ昇格し、StrictUntrackedExistingProtection・InitializationPending・PolicySha256 を必須検証化。
    // これにより v0.7.16〜v0.7.19 の旧ポータブル版が新形式を誤読・コンパクションして厳格保護設定を消失させることを防止する。
    public const int CurrentSchemaVersion = 3;
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public long Generation { get; set; } = 1;
    public long BaseSeq { get; set; } = 0;
    public string EntriesSha256 { get; set; } = "";
    public string PolicySha256 { get; set; } = "";
    public string MigratedLegacyBaseSha256 { get; set; } = "";
    public string MigratedLegacyWalSha256 { get; set; } = "";
    // P1-01: ベースJSON欠落・未作成の区別不能な旧WALのみ移行では true を永続保持し、
    // 所有権不明な既存ローカルファイルへの無確認上書き・誤スキップを防止する
    public bool StrictUntrackedExistingProtection { get; set; } = false;
    // P2-03: 移行・初回初期化の途中のみ true。通常運用開始前に false へ確定し、
    // 移行完了後の WAL・サイドカー同時消失による巻き戻りを厳格拒否する
    public bool InitializationPending { get; set; } = false;
    // P2-06: 新形式確定後は true を永続化し、PolicySha256 で保護する。
    // 全レコードから PrevH/H が欠落した WAL による整合性検証回避を防止する。
    public bool RequireWalHashChain { get; set; } = false;
    public Dictionary<string, DownloadOwnershipEntry> Entries { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed class DownloadOwnershipWalRecord
{
    public string Op { get; set; } = "";
    public string K { get; set; } = "";
    public string S { get; set; } = "";
    public bool C { get; set; } = false;
    public string P { get; set; } = "";
    public long G { get; set; } = 0;
    public long Seq { get; set; } = 0;
    public string PrevH { get; set; } = "";
    public string H { get; set; } = "";
}

/// <summary>
/// P2-02: リモートフォルダ階層とローカルフォルダ階層の一意対応を管理し、
/// 大文字小文字差異（/App vs /app）や Windows 非対応文字のハッシュ変換衝突（/data:a vs /data_a_4abbbad1）で
/// 異なるリモートフォルダが同じローカルフォルダへ統合されるのを防止するマッパー。
/// </summary>
/// <summary>
/// P1-01 (v1.1.2): アップロード・プレビュー実行時のセッションおよびリモート保存先の一致を厳密検証するガード。
/// 確認ダイアログ表示中に一覧更新や再接続が発生しても、確認時と異なる接続先・フォルダへ送信することを完全に防止する。
/// </summary>
public static class TransferSessionGuard
{
    public static bool CanProceedWithConfirmedTarget(
        bool isRemoteViewBoundToActiveSession,
        string expectedSessionId,
        string currentSessionId,
        string expectedRemotePath,
        string currentRemotePath)
    {
        if (!isRemoteViewBoundToActiveSession) return false;
        if (string.IsNullOrWhiteSpace(expectedSessionId) || string.IsNullOrWhiteSpace(currentSessionId)) return false;
        if (!string.Equals(expectedSessionId, currentSessionId, StringComparison.Ordinal)) return false;
        if (string.IsNullOrWhiteSpace(expectedRemotePath) || string.IsNullOrWhiteSpace(currentRemotePath)) return false;
        return string.Equals(
            FtpTransferEngine.ValidateExactRemotePath(expectedRemotePath),
            FtpTransferEngine.ValidateExactRemotePath(currentRemotePath),
            StringComparison.Ordinal);
    }

    public static bool CanStartRemoteOperation(
        bool isConfigured,
        bool isConnecting,
        bool isDisconnecting,
        bool isRemoteListValid,
        string remoteLoadedSessionId,
        string activeSessionId,
        string remoteLoadedPath,
        bool isTransferring,
        bool isRemoteMutationRunning,
        bool isRecoveryOperationRunning)
        => isConfigured &&
           !isConnecting &&
           !isDisconnecting &&
           isRemoteListValid &&
           !string.IsNullOrEmpty(remoteLoadedSessionId) &&
           !string.IsNullOrEmpty(remoteLoadedPath) &&
           string.Equals(remoteLoadedSessionId, activeSessionId, StringComparison.Ordinal) &&
           !isTransferring &&
           !isRemoteMutationRunning &&
           !isRecoveryOperationRunning;
}

/// <summary>
/// P1-02 (v1.1.2): アップロード前バックアップが ON のとき、保存先フォルダが未設定・不正・リパースポイントの場合は
/// 決して「バックアップなし (null)」へ変換せず必ず拒否する厳格バリデータ。
/// </summary>
public static class UploadBackupConfigValidator
{
    public static bool TryValidate(
        bool backupEnabled,
        string? rawBackupDir,
        string siteLabel,
        out UploadBackupConfig? config,
        out string errorReason)
    {
        config = null;
        errorReason = "";
        if (!backupEnabled)
        {
            return true;
        }

        string trimmed = (rawBackupDir ?? "").Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            errorReason = "backup.dir_required";
            return false;
        }

        try
        {
            string fullDir = Path.GetFullPath(trimmed);
            FtpTransferEngine.ValidateNoReparsePointFromRoot(fullDir);
            Directory.CreateDirectory(fullDir);
            string safeSite = string.IsNullOrWhiteSpace(siteLabel) ? "site" : siteLabel.Trim();
            config = new UploadBackupConfig(fullDir, safeSite, AbortOnBackupFailure: true);
            return true;
        }
        catch (Exception ex)
        {
            errorReason = ex.Message;
            return false;
        }
    }
}

/// <summary>
/// P2-11 (v1.1.2): 大量ダウンロードの計画段階（プレビュー・衝突解決）で親フォルダの列挙結果をキャッシュし、
/// 同一フォルダへの数千ファイル保存時に O(N^2) のディレクトリ列挙が発生することを防ぐキャッシュ。
/// コミット直前の実ディスク検証ではキャッシュを使わずライブ確認を維持する。
/// </summary>
internal sealed class DirectoryEntryLookupCache
{
    private sealed record CachedEntries(
        Dictionary<string, string> DirectoriesByLower,
        Dictionary<string, string> FilesByLower);

    private readonly Dictionary<string, CachedEntries> _cache = new(StringComparer.OrdinalIgnoreCase);

    internal int DiskEnumerationCount { get; private set; }

    private CachedEntries? GetOrLoad(string dirPath)
    {
        if (string.IsNullOrWhiteSpace(dirPath)) return null;
        string norm = DownloadPathOwnershipMap.NormalizeLocalKey(dirPath);
        if (_cache.TryGetValue(norm, out var existing))
        {
            return existing;
        }

        if (!Directory.Exists(dirPath)) return null;

        DiskEnumerationCount++;
        var dirs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (string d in Directory.EnumerateDirectories(dirPath))
            {
                string? name = Path.GetFileName(d);
                if (!string.IsNullOrEmpty(name)) dirs.TryAdd(name, name);
            }
            foreach (string f in Directory.EnumerateFiles(dirPath))
            {
                string? name = Path.GetFileName(f);
                if (!string.IsNullOrEmpty(name)) files.TryAdd(name, name);
            }
        }
        catch
        {
            return null;
        }

        var loaded = new CachedEntries(dirs, files);
        _cache[norm] = loaded;
        return loaded;
    }

    public bool TryGetActualDirectoryNameCaseInsensitive(string parentDir, string expectedLeaf, out string? actualName)
    {
        actualName = null;
        var entries = GetOrLoad(parentDir);
        if (entries == null) return false;
        return entries.DirectoriesByLower.TryGetValue(expectedLeaf, out actualName);
    }

    public bool TryGetActualFileNameCaseInsensitive(string parentDir, string expectedLeaf, out string? actualName)
    {
        actualName = null;
        var entries = GetOrLoad(parentDir);
        if (entries == null) return false;
        return entries.FilesByLower.TryGetValue(expectedLeaf, out actualName);
    }
}

public sealed class RemoteDirectoryLocalPathMapper
{
    private readonly string _baseDir;
    private readonly Dictionary<string, string> _remoteToLocalDir = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _localToRemoteDir = new(StringComparer.OrdinalIgnoreCase);
    // P2-02 (v0.7.32): 同一バッチ内で予約済みの通常ファイルパスも追跡し、ファイル名とフォルダ名の衝突を双方から遮断する
    private readonly HashSet<string> _reservedFilePaths = new(StringComparer.OrdinalIgnoreCase);

    public RemoteDirectoryLocalPathMapper(string baseDir)
    {
        _baseDir = FtpTransferEngine.NormalizeDirectoryPathPreservingRoot(baseDir);
    }

    internal void RegisterReservedFilePath(string localFilePath)
    {
        if (string.IsNullOrWhiteSpace(localFilePath)) return;
        _reservedFilePaths.Add(DownloadPathOwnershipMap.NormalizeLocalKey(localFilePath));
    }

    internal bool IsReservedDirectoryPath(string localPath)
    {
        if (string.IsNullOrWhiteSpace(localPath)) return false;
        return _localToRemoteDir.ContainsKey(DownloadPathOwnershipMap.NormalizeLocalKey(localPath));
    }

    internal bool IsReservedFilePath(string localPath)
    {
        if (string.IsNullOrWhiteSpace(localPath)) return false;
        return _reservedFilePaths.Contains(DownloadPathOwnershipMap.NormalizeLocalKey(localPath));
    }

    internal string ResolveLocalDirectoryForRemoteFile(
        string remoteFullPath,
        string resourceKey,
        out bool dirWasRenamed,
        DownloadOwnershipIndex? ownershipIndex = null,
        bool checkDiskCaseConflict = false,
        string? remoteDirPrefixBase = null,
        DirectoryEntryLookupCache? dirLookupCache = null)
    {
        dirWasRenamed = false;
        var invalidChars = PlatformServices.PathService.GetPortableInvalidFileNameChars();
        var rawSegments = remoteFullPath
            .Replace("\r", "")
            .Replace("\n", "")
            .Replace("\0", "")
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(s => s is not ("." or ".."))
            .ToArray();

        if (rawSegments.Length <= 1)
        {
            return _baseDir;
        }

        string currentLocalDir = _baseDir;
        string remoteDirPrefix = string.IsNullOrWhiteSpace(remoteDirPrefixBase)
            ? ""
            : "/" + string.Join("/", remoteDirPrefixBase.Split('/', StringSplitOptions.RemoveEmptyEntries));
        for (int i = 0; i < rawSegments.Length - 1; i++)
        {
            string rawSeg = rawSegments[i];
            remoteDirPrefix += "/" + rawSeg;
            string remoteDirKey = string.IsNullOrWhiteSpace(resourceKey)
                ? remoteDirPrefix
                : DownloadPathOwnershipMap.BuildSourceKey(resourceKey, remoteDirPrefix);

            string sanitizedSeg = FtpTransferEngine.SanitizeWindowsSegmentWithHash(rawSeg, invalidChars, preserveExtension: false);
            if (!string.Equals(sanitizedSeg, rawSeg, StringComparison.Ordinal))
            {
                dirWasRenamed = true;
            }

            if (_remoteToLocalDir.TryGetValue(remoteDirKey, out string? cachedLocalDir))
            {
                string expectedNormal = Path.Combine(currentLocalDir, sanitizedSeg);
                if (!string.Equals(cachedLocalDir, expectedNormal, StringComparison.Ordinal))
                {
                    dirWasRenamed = true;
                }
                currentLocalDir = cachedLocalDir;
                continue;
            }

            // セッションまたぎの再利用: 同一リモートフォルダの確定済み既存ローカルフォルダが親配下にあれば再利用
            string? reusedExisting = ownershipIndex?.TryFindConfirmedLocalDirForRemoteDir(remoteDirKey, currentLocalDir);
            if (!string.IsNullOrEmpty(reusedExisting))
            {
                string normReused = DownloadPathOwnershipMap.NormalizeLocalKey(reusedExisting);
                bool blockedByFile = _reservedFilePaths.Contains(normReused) || File.Exists(reusedExisting);
                if (!blockedByFile &&
                    (!_localToRemoteDir.TryGetValue(normReused, out string? existingOwner) ||
                     string.Equals(existingOwner, remoteDirKey, StringComparison.Ordinal)))
                {
                    _remoteToLocalDir[remoteDirKey] = reusedExisting;
                    _localToRemoteDir[normReused] = remoteDirKey;
                    string expectedNormal = Path.Combine(currentLocalDir, sanitizedSeg);
                    if (!string.Equals(reusedExisting, expectedNormal, StringComparison.Ordinal))
                    {
                        dirWasRenamed = true;
                    }
                    currentLocalDir = reusedExisting;
                    continue;
                }
            }

            string candidateDir = Path.Combine(currentLocalDir, sanitizedSeg);

            bool HasDirConflict(string testDir, string expectedLeaf)
            {
                string normTest = DownloadPathOwnershipMap.NormalizeLocalKey(testDir);
                if (_localToRemoteDir.TryGetValue(normTest, out string? batchOwner) &&
                    !string.Equals(batchOwner, remoteDirKey, StringComparison.Ordinal))
                {
                    return true;
                }

                // P2-02 (v0.7.32): 同バッチ内で通常ファイルとして予約済み、またはディスク上に同名ファイルが実在する場合は衝突
                if (_reservedFilePaths.Contains(normTest) || File.Exists(testDir))
                {
                    return true;
                }

                // v1.1.1: 大文字小文字区別FS(Linux)でも、所有権マップ上に同名ファイル(大文字小文字違い含む)が登録済みなら衝突として分離する
                if (ownershipIndex != null &&
                    (ownershipIndex.HasDifferentRemoteDirOwner(normTest, remoteDirKey) ||
                     ownershipIndex.Entries.ContainsKey(normTest)))
                {
                    return true;
                }

                if (checkDiskCaseConflict)
                {
                    if (dirLookupCache != null)
                    {
                        if (dirLookupCache.TryGetActualDirectoryNameCaseInsensitive(currentLocalDir, expectedLeaf, out string? actualDir) &&
                            !string.IsNullOrEmpty(actualDir) &&
                            !string.Equals(actualDir, expectedLeaf, StringComparison.Ordinal))
                        {
                            return true;
                        }
                        if (dirLookupCache.TryGetActualFileNameCaseInsensitive(currentLocalDir, expectedLeaf, out _))
                        {
                            return true;
                        }
                    }
                    else if (Directory.Exists(currentLocalDir))
                    {
                        var ciOpts = new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive };
                        string? actualDirOnDisk = Directory.EnumerateDirectories(currentLocalDir, expectedLeaf, ciOpts)
                            .Select(Path.GetFileName)
                            .FirstOrDefault(n => string.Equals(n, expectedLeaf, StringComparison.OrdinalIgnoreCase));
                        if (!string.IsNullOrEmpty(actualDirOnDisk) &&
                            !string.Equals(actualDirOnDisk, expectedLeaf, StringComparison.Ordinal))
                        {
                            return true;
                        }
                        bool caseInsensitiveFileExists = Directory.EnumerateFiles(currentLocalDir, expectedLeaf, ciOpts)
                            .Select(Path.GetFileName)
                            .Any(n => string.Equals(n, expectedLeaf, StringComparison.OrdinalIgnoreCase));
                        if (caseInsensitiveFileExists)
                        {
                            return true;
                        }
                    }
                }

                return false;
            }

            string chosenDir = candidateDir;
            if (HasDirConflict(candidateDir, sanitizedSeg))
            {
                dirWasRenamed = true;
                string dirHash = FtpTransferEngine.ComputeShortDeterministicHash(remoteDirKey);
                string firstAltLeaf = FtpTransferEngine.BuildBoundedDirectoryNameWithSuffix(sanitizedSeg, $"_{dirHash}");
                string firstAltDir = Path.Combine(currentLocalDir, firstAltLeaf);
                if (!HasDirConflict(firstAltDir, firstAltLeaf))
                {
                    chosenDir = firstAltDir;
                }
                else
                {
                    chosenDir = "";
                    for (int n = 2; n < 10000; n++)
                    {
                        string altLeaf = FtpTransferEngine.BuildBoundedDirectoryNameWithSuffix(sanitizedSeg, $"_{dirHash}_{n}");
                        string altDir = Path.Combine(currentLocalDir, altLeaf);
                        if (!HasDirConflict(altDir, altLeaf))
                        {
                            chosenDir = altDir;
                            break;
                        }
                    }
                    if (string.IsNullOrEmpty(chosenDir))
                    {
                        throw new IOException($"衝突しないローカルフォルダ名を確保できませんでした: {remoteDirPrefix}");
                    }
                }
            }

            string normChosen = DownloadPathOwnershipMap.NormalizeLocalKey(chosenDir);
            _remoteToLocalDir[remoteDirKey] = chosenDir;
            _localToRemoteDir[normChosen] = remoteDirKey;
            currentLocalDir = chosenDir;
        }

        return currentLocalDir;
    }
}

internal sealed class DownloadOwnershipIndex
{
    public Dictionary<string, DownloadOwnershipEntry> Entries { get; }
    public bool StrictUntrackedExistingProtection { get; set; }
    private readonly Dictionary<string, HashSet<string>> _confirmedPathsBySourceKey;
    private readonly HashSet<string> _recanonicalizableKeys;
    // P2-02: 確定済みファイルから導出した階層別フォルダ所有権インデックス（O(1) 衝突判定・再利用用）
    private readonly Dictionary<string, Dictionary<string, int>> _confirmedRemoteDirCountsByLocalDir;
    private readonly Dictionary<string, HashSet<string>> _confirmedLocalDirsByRemoteDir;

    private DownloadOwnershipIndex(
        Dictionary<string, DownloadOwnershipEntry> entries,
        Dictionary<string, HashSet<string>> confirmedBySource,
        HashSet<string> recanonicalizableKeys,
        Dictionary<string, Dictionary<string, int>> confirmedRemoteDirCountsByLocalDir,
        Dictionary<string, HashSet<string>> confirmedLocalDirsByRemoteDir,
        bool strictUntrackedExistingProtection)
    {
        Entries = entries;
        _confirmedPathsBySourceKey = confirmedBySource;
        _recanonicalizableKeys = recanonicalizableKeys;
        _confirmedRemoteDirCountsByLocalDir = confirmedRemoteDirCountsByLocalDir;
        _confirmedLocalDirsByRemoteDir = confirmedLocalDirsByRemoteDir;
        StrictUntrackedExistingProtection = strictUntrackedExistingProtection;
    }

    public static DownloadOwnershipIndex Empty => new(
        new Dictionary<string, DownloadOwnershipEntry>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, HashSet<string>>(StringComparer.Ordinal),
        new HashSet<string>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, HashSet<string>>(StringComparer.Ordinal),
        strictUntrackedExistingProtection: false);

    public bool HasRecanonicalizableKeys => _recanonicalizableKeys.Count > 0;

    private static void AddConfirmedDirLinksCore(
        Dictionary<string, Dictionary<string, int>> remoteCountsByLocalDir,
        Dictionary<string, HashSet<string>> localDirsByRemoteDir,
        string normLocalFileKey,
        string sourceKey)
    {
        if (!DownloadPathOwnershipMap.TrySplitSourceKey(sourceKey, out string rk, out string remoteFullPath)) return;
        var rawRemoteSegs = remoteFullPath
            .Replace("\r", "")
            .Replace("\n", "")
            .Replace("\0", "")
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(s => s is not ("." or ".."))
            .ToArray();
        if (rawRemoteSegs.Length <= 1) return;

        string? curDir = Path.GetDirectoryName(normLocalFileKey);
        for (int level = rawRemoteSegs.Length - 2; level >= 0; level--)
        {
            if (string.IsNullOrEmpty(curDir)) break;
            string? root = Path.GetPathRoot(curDir);
            if (!string.IsNullOrEmpty(root) &&
                string.Equals(curDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                              root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                              StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            string normDir = DownloadPathOwnershipMap.NormalizeLocalKey(curDir);
            string remoteDirPath = "/" + string.Join("/", rawRemoteSegs.Take(level + 1));
            string remoteDirKey = DownloadPathOwnershipMap.BuildSourceKey(rk, remoteDirPath);

            if (!remoteCountsByLocalDir.TryGetValue(normDir, out var counts))
            {
                counts = new Dictionary<string, int>(StringComparer.Ordinal);
                remoteCountsByLocalDir[normDir] = counts;
            }
            counts.TryGetValue(remoteDirKey, out int prevCount);
            counts[remoteDirKey] = prevCount + 1;

            if (prevCount == 0)
            {
                if (!localDirsByRemoteDir.TryGetValue(remoteDirKey, out var dirSet))
                {
                    dirSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    localDirsByRemoteDir[remoteDirKey] = dirSet;
                }
                dirSet.Add(normDir);
            }

            curDir = Path.GetDirectoryName(curDir);
        }
    }

    private static void RemoveConfirmedDirLinksCore(
        Dictionary<string, Dictionary<string, int>> remoteCountsByLocalDir,
        Dictionary<string, HashSet<string>> localDirsByRemoteDir,
        string normLocalFileKey,
        string sourceKey)
    {
        if (!DownloadPathOwnershipMap.TrySplitSourceKey(sourceKey, out string rk, out string remoteFullPath)) return;
        var rawRemoteSegs = remoteFullPath
            .Replace("\r", "")
            .Replace("\n", "")
            .Replace("\0", "")
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(s => s is not ("." or ".."))
            .ToArray();
        if (rawRemoteSegs.Length <= 1) return;

        string? curDir = Path.GetDirectoryName(normLocalFileKey);
        for (int level = rawRemoteSegs.Length - 2; level >= 0; level--)
        {
            if (string.IsNullOrEmpty(curDir)) break;
            string? root = Path.GetPathRoot(curDir);
            if (!string.IsNullOrEmpty(root) &&
                string.Equals(curDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                              root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                              StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            string normDir = DownloadPathOwnershipMap.NormalizeLocalKey(curDir);
            string remoteDirPath = "/" + string.Join("/", rawRemoteSegs.Take(level + 1));
            string remoteDirKey = DownloadPathOwnershipMap.BuildSourceKey(rk, remoteDirPath);

            if (remoteCountsByLocalDir.TryGetValue(normDir, out var counts) &&
                counts.TryGetValue(remoteDirKey, out int prevCount))
            {
                if (prevCount <= 1)
                {
                    counts.Remove(remoteDirKey);
                    if (counts.Count == 0) remoteCountsByLocalDir.Remove(normDir);
                    if (localDirsByRemoteDir.TryGetValue(remoteDirKey, out var dirSet))
                    {
                        dirSet.Remove(normDir);
                        if (dirSet.Count == 0) localDirsByRemoteDir.Remove(remoteDirKey);
                    }
                }
                else
                {
                    counts[remoteDirKey] = prevCount - 1;
                }
            }

            curDir = Path.GetDirectoryName(curDir);
        }
    }

    public bool HasDifferentRemoteDirOwner(string normalizedLocalDir, string expectedRemoteDirKey)
    {
        if (string.IsNullOrWhiteSpace(normalizedLocalDir) || string.IsNullOrWhiteSpace(expectedRemoteDirKey))
        {
            return false;
        }
        if (!_confirmedRemoteDirCountsByLocalDir.TryGetValue(normalizedLocalDir, out var counts) || counts.Count == 0)
        {
            return false;
        }
        foreach (string ownerDirKey in counts.Keys)
        {
            if (!string.Equals(ownerDirKey, expectedRemoteDirKey, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    public string? TryFindConfirmedLocalDirForRemoteDir(string expectedRemoteDirKey, string currentParentLocalDir)
    {
        if (string.IsNullOrWhiteSpace(expectedRemoteDirKey) || string.IsNullOrWhiteSpace(currentParentLocalDir))
        {
            return null;
        }
        if (!_confirmedLocalDirsByRemoteDir.TryGetValue(expectedRemoteDirKey, out var dirs) || dirs.Count == 0)
        {
            return null;
        }

        string canonicalParent = DownloadPathOwnershipMap.NormalizeLocalKey(currentParentLocalDir);
        foreach (string mappedDir in dirs)
        {
            if (HasDifferentRemoteDirOwner(mappedDir, expectedRemoteDirKey)) continue;
            string? rawParent = Path.GetDirectoryName(mappedDir);
            if (string.IsNullOrEmpty(rawParent)) continue;
            if (!string.Equals(DownloadPathOwnershipMap.NormalizeLocalKey(rawParent), canonicalParent, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string projected = Path.Combine(currentParentLocalDir, Path.GetFileName(mappedDir));
            if (Directory.Exists(projected) || Directory.Exists(mappedDir))
            {
                return projected;
            }
        }
        return null;
    }

    public static DownloadOwnershipIndex BuildFrom(
        Dictionary<string, DownloadOwnershipEntry> entries,
        bool strictUntrackedExistingProtection = false)
    {
        var reverse = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var recan = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dirCounts = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
        var dirReverse = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var kv in entries)
        {
            if (LocalPathCanonicalizer.IsPotentiallyRecanonicalizableKey(kv.Key))
            {
                recan.Add(kv.Key);
            }
            if (kv.Value.Confirmed && !string.IsNullOrWhiteSpace(kv.Value.SourceKey))
            {
                if (!reverse.TryGetValue(kv.Value.SourceKey, out var set))
                {
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    reverse[kv.Value.SourceKey] = set;
                }
                set.Add(kv.Key);
                AddConfirmedDirLinksCore(dirCounts, dirReverse, kv.Key, kv.Value.SourceKey);
            }
        }
        return new DownloadOwnershipIndex(entries, reverse, recan, dirCounts, dirReverse, strictUntrackedExistingProtection);
    }

    public DownloadOwnershipIndex Clone()
    {
        var copy = new Dictionary<string, DownloadOwnershipEntry>(Entries.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in Entries)
        {
            copy[kv.Key] = new DownloadOwnershipEntry
            {
                SourceKey = kv.Value.SourceKey,
                Confirmed = kv.Value.Confirmed,
                PreviousSourceKey = kv.Value.PreviousSourceKey
            };
        }
        return BuildFrom(copy, StrictUntrackedExistingProtection);
    }

    public void SetEntry(string normalizedKey, DownloadOwnershipEntry entry)
    {
        if (Entries.TryGetValue(normalizedKey, out var old) &&
            old.Confirmed &&
            !string.IsNullOrWhiteSpace(old.SourceKey))
        {
            if (_confirmedPathsBySourceKey.TryGetValue(old.SourceKey, out var oldSet))
            {
                oldSet.Remove(normalizedKey);
                if (oldSet.Count == 0) _confirmedPathsBySourceKey.Remove(old.SourceKey);
            }
            RemoveConfirmedDirLinksCore(_confirmedRemoteDirCountsByLocalDir, _confirmedLocalDirsByRemoteDir, normalizedKey, old.SourceKey);
        }

        Entries[normalizedKey] = entry;
        if (LocalPathCanonicalizer.IsPotentiallyRecanonicalizableKey(normalizedKey))
        {
            _recanonicalizableKeys.Add(normalizedKey);
        }

        if (entry.Confirmed && !string.IsNullOrWhiteSpace(entry.SourceKey))
        {
            if (!_confirmedPathsBySourceKey.TryGetValue(entry.SourceKey, out var newSet))
            {
                newSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _confirmedPathsBySourceKey[entry.SourceKey] = newSet;
            }
            newSet.Add(normalizedKey);
            AddConfirmedDirLinksCore(_confirmedRemoteDirCountsByLocalDir, _confirmedLocalDirsByRemoteDir, normalizedKey, entry.SourceKey);
        }
    }

    public void RemoveEntry(string normalizedKey)
    {
        if (Entries.TryGetValue(normalizedKey, out var old) &&
            old.Confirmed &&
            !string.IsNullOrWhiteSpace(old.SourceKey))
        {
            if (_confirmedPathsBySourceKey.TryGetValue(old.SourceKey, out var oldSet))
            {
                oldSet.Remove(normalizedKey);
                if (oldSet.Count == 0) _confirmedPathsBySourceKey.Remove(old.SourceKey);
            }
            RemoveConfirmedDirLinksCore(_confirmedRemoteDirCountsByLocalDir, _confirmedLocalDirsByRemoteDir, normalizedKey, old.SourceKey);
        }
        Entries.Remove(normalizedKey);
        _recanonicalizableKeys.Remove(normalizedKey);
    }

    public bool AnyKeyNeedsRecanonicalization()
    {
        if (_recanonicalizableKeys.Count == 0) return false;

        bool usingTestHook = LocalPathCanonicalizer.OverrideForTest != null;
        HashSet<char>? unchangedDrives = usingTestHook ? null : new HashSet<char>();

        foreach (string key in _recanonicalizableKeys)
        {
            if (!usingTestHook && !key.Contains('~') && key.Length >= 2 && char.IsLetter(key[0]) && key[1] == ':')
            {
                char drive = char.ToUpperInvariant(key[0]);
                if (unchangedDrives!.Contains(drive)) continue;

                string canon = DownloadPathOwnershipMap.NormalizeLocalKey(key);
                if (!string.Equals(canon, key, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                unchangedDrives.Add(drive);
            }
            else
            {
                string canon = DownloadPathOwnershipMap.NormalizeLocalKey(key);
                if (!string.Equals(canon, key, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public IReadOnlyCollection<string>? GetConfirmedPathsForSource(string sourceKey)
    {
        if (string.IsNullOrWhiteSpace(sourceKey)) return null;
        return _confirmedPathsBySourceKey.TryGetValue(sourceKey, out var set) ? set : null;
    }
}

/// <summary>
/// P1-01 / P2-03 / P2-04:
/// プロセス間 Mutex 保護下の SchemaVersion=3 世代・PolicySha256・末尾Seq管理付き Append-Only WAL 永続所有権マップ。
/// ・SchemaVersion=3 で StrictUntrackedExistingProtection / InitializationPending / PolicySha256 を必須検証し、
///   旧ポータブル版(v0.7.16〜v0.7.19)による保護設定無視やコンパクション消失を防止
/// ・移行・初回初期化完了時に InitializationPending=false かつ移行一時ハッシュを消去し、通常運用後の巻き戻りを拒否
/// ・旧WALが残存する間は WAL追記・コンパクション・NAS再正規化を含むすべての世代変更を共通ガードで禁止し、
///   ロック解除後に清掃してから安全に再開する
/// </summary>
internal static class DownloadPathOwnershipMap
{
    private const string CrossProcessMutexName = @"Local\FTPDX.DownloadOwnership.Lock";
    private const int DefaultCompactThresholdLines = 2000;
    private const string ConflictOwnerPrefix = "__CONFLICT__|";
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = false };

    private static int _diskLoadCount;
    private static int _fullBaseSaveCount;
    private static int _initialSchemaSaveCount;
    private static int _walAppendCount;

    private static string? _cachedMapPath;
    private static bool _cachedBaseExists;
    private static long _cachedBaseLength;
    private static long _cachedBaseWriteTicks;
    private static bool _cachedWalExists;
    private static long _cachedWalLength;
    private static long _cachedWalWriteTicks;
    private static bool _cachedGenExists;
    private static long _cachedGenLength;
    private static long _cachedGenWriteTicks;
    private static int _cachedWalLineCount;
    private static long _cachedGeneration = 1;
    private static long _cachedBaseSeq = 0;
    private static long _cachedCurrentSeq = 0;
    private static bool _cachedHasWalMarker = false;
    private static bool _cachedStaleWalBlocksAppend = false;
    private static bool _cachedStrictUntrackedProtection = false;
    private static bool _cachedInitializationPending = false;
    private static string _cachedWalChainHash = "";
    private static bool _cachedWalChainedMode = false;
    private static bool _cachedRequireWalHashChain = false;
    private static IncrementalHash? _cachedWalPrefixHasher;
    private static DownloadOwnershipIndex? _cachedIndex;

    private static string? _mapDirectoryOverride;
    internal static string? MapDirectoryOverride
    {
        get => _mapDirectoryOverride;
        set
        {
            _mapDirectoryOverride = value;
            InvalidateInMemoryCache();
        }
    }

    internal static TimeSpan? LockTimeoutOverride { get; set; }
    internal static int? CompactThresholdOverride { get; set; }
    internal static Action<string, string>? LegacyBackupCopyOverrideForTest { get; set; }
    internal static Action<string>? MigrationStepHookForTest { get; set; }

    internal static int DiskLoadCount => Volatile.Read(ref _diskLoadCount);
    internal static int FullBaseSaveCount => Volatile.Read(ref _fullBaseSaveCount);
    internal static int InitialSchemaSaveCount => Volatile.Read(ref _initialSchemaSaveCount);
    internal static int WalAppendCount => Volatile.Read(ref _walAppendCount);

    internal static void ResetMetrics()
    {
        Interlocked.Exchange(ref _diskLoadCount, 0);
        Interlocked.Exchange(ref _fullBaseSaveCount, 0);
        Interlocked.Exchange(ref _initialSchemaSaveCount, 0);
        Interlocked.Exchange(ref _walAppendCount, 0);
    }

    internal static void ResetDiskLoadCount() => ResetMetrics();

    internal static void InvalidateInMemoryCache()
    {
        _cachedIndex = null;
        _cachedMapPath = null;
        _cachedBaseExists = false;
        _cachedBaseLength = 0;
        _cachedBaseWriteTicks = 0;
        _cachedWalExists = false;
        _cachedWalLength = 0;
        _cachedWalWriteTicks = 0;
        _cachedGenExists = false;
        _cachedGenLength = 0;
        _cachedGenWriteTicks = 0;
        _cachedWalLineCount = 0;
        _cachedGeneration = 1;
        _cachedBaseSeq = 0;
        _cachedCurrentSeq = 0;
        _cachedHasWalMarker = false;
        _cachedStaleWalBlocksAppend = false;
        _cachedStrictUntrackedProtection = false;
        _cachedInitializationPending = false;
        _cachedWalChainHash = "";
        _cachedWalChainedMode = false;
        _cachedRequireWalHashChain = false;
        try { _cachedWalPrefixHasher?.Dispose(); } catch { }
        _cachedWalPrefixHasher = null;
    }

    internal static string BaseDirPath => string.IsNullOrWhiteSpace(_mapDirectoryOverride)
        ? PlatformServices.AppDataPaths.GetAppDataDirectory()
        : _mapDirectoryOverride!;

    internal static string MapFilePath => Path.Combine(BaseDirPath, "download_path_map.json");
    internal static string WalFilePath => Path.Combine(BaseDirPath, "download_path_map.wal");
    internal static string GenFilePath => Path.Combine(BaseDirPath, "download_path_map.gen");

    internal static string GetMutexName() => string.IsNullOrWhiteSpace(_mapDirectoryOverride)
        ? CrossProcessMutexName
        : $"Local\\FTPDX.DownloadOwnership.{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_mapDirectoryOverride!))).ToLowerInvariant()[..12]}";

    internal static string NormalizeLocalKey(string localPath)
        => LocalPathCanonicalizer.CanonicalizeForOwnershipKey(localPath);

    private const string StructuredKeyPrefix = "v2:";
    internal const string ExternalFileOwnerSentinel = "__EXTERNAL_FILE_PROTECTED__";

    /// <summary>
    /// P2-04: 区切り文字 '|' の衝突を防ぐ所有権識別キー生成。
    /// 通常キー（host/port/user/path に '|' が含まれず 'v2:' 始まりでもない）は既存データ互換の形式を維持し、
    /// '|' や 'v2:' を含む任意要素がある場合は長さプレフィックス付き構造化形式(v2:&lt;len&gt;:&lt;rk&gt;|&lt;len&gt;:&lt;path&gt;)で単射化する。
    /// </summary>
    public static string BuildSourceKey(string resourceKey, string remoteFullPath)
    {
        string rk = resourceKey ?? "";
        string path = remoteFullPath ?? "";
        bool needsStructured =
            rk.StartsWith(StructuredKeyPrefix, StringComparison.OrdinalIgnoreCase) ||
            rk.Count(c => c == '|') != 2 ||
            path.Contains('|');
        return needsStructured
            ? $"{StructuredKeyPrefix}{rk.Length}:{rk}|{path.Length}:{path}"
            : $"{rk}|{path}";
    }

    /// <summary>
    /// P2-04: 旧形式の単純 '|' 連結キーのうち、'|' が 4 個以上含まれていて複数アカウント/パス間で曖昧衝突し得るキーを判定する。
    /// 曖昧な旧キーは同一所有者としての上書き許可・同一サイズスキップには使用せず厳格保護を維持する。
    /// </summary>
    internal static bool IsAmbiguousLegacySourceKey(string? sourceKey)
    {
        if (string.IsNullOrWhiteSpace(sourceKey)) return false;
        if (sourceKey.StartsWith(StructuredKeyPrefix, StringComparison.Ordinal)) return false;
        if (sourceKey.StartsWith(ConflictOwnerPrefix, StringComparison.Ordinal)) return true;
        return sourceKey.Count(c => c == '|') > 3;
    }

    /// <summary>
    /// P2-02: SourceKey（通常形式または v2: 構造化形式）を (resourceKey, remoteFullPath) へ厳密分解する。
    /// 衝突・外部保護センチネル・曖昧な旧形式キーに対しては false を返す。
    /// </summary>
    internal static bool TrySplitSourceKey(string? sourceKey, out string resourceKey, out string remoteFullPath)
    {
        resourceKey = "";
        remoteFullPath = "";
        if (string.IsNullOrWhiteSpace(sourceKey)) return false;
        if (string.Equals(sourceKey, ExternalFileOwnerSentinel, StringComparison.Ordinal)) return false;
        if (sourceKey.StartsWith(ConflictOwnerPrefix, StringComparison.Ordinal)) return false;

        if (sourceKey.StartsWith(StructuredKeyPrefix, StringComparison.Ordinal))
        {
            int idx = StructuredKeyPrefix.Length;
            int colon1 = sourceKey.IndexOf(':', idx);
            if (colon1 <= idx || !int.TryParse(sourceKey[idx..colon1], out int rkLen) || rkLen < 0) return false;
            int rkStart = colon1 + 1;
            if (rkStart + rkLen >= sourceKey.Length || sourceKey[rkStart + rkLen] != '|') return false;
            string rk = sourceKey.Substring(rkStart, rkLen);

            int pathLenStart = rkStart + rkLen + 1;
            int colon2 = sourceKey.IndexOf(':', pathLenStart);
            if (colon2 <= pathLenStart || !int.TryParse(sourceKey[pathLenStart..colon2], out int pathLen) || pathLen < 0) return false;
            int pathStart = colon2 + 1;
            if (pathStart + pathLen != sourceKey.Length) return false;
            string path = sourceKey.Substring(pathStart, pathLen);
            if (string.IsNullOrWhiteSpace(rk) || string.IsNullOrWhiteSpace(path)) return false;

            resourceKey = rk;
            remoteFullPath = path;
            return true;
        }

        if (IsAmbiguousLegacySourceKey(sourceKey)) return false;
        int p1 = sourceKey.IndexOf('|');
        if (p1 < 0) return false;
        int p2 = sourceKey.IndexOf('|', p1 + 1);
        if (p2 < 0) return false;
        int p3 = sourceKey.IndexOf('|', p2 + 1);
        if (p3 < 0) return false;
        if (sourceKey.IndexOf('|', p3 + 1) >= 0) return false;

        string legRk = sourceKey[..p3];
        string legPath = sourceKey[(p3 + 1)..];
        if (string.IsNullOrWhiteSpace(legRk) || string.IsNullOrWhiteSpace(legPath)) return false;

        resourceKey = legRk;
        remoteFullPath = legPath;
        return true;
    }

    internal static bool IsExactTrustedOwnerMatch(string? storedSourceKey, string? expectedSourceKey)
    {
        if (string.IsNullOrWhiteSpace(storedSourceKey) || string.IsNullOrWhiteSpace(expectedSourceKey)) return false;
        if (string.Equals(storedSourceKey, ExternalFileOwnerSentinel, StringComparison.Ordinal)) return false;
        if (IsAmbiguousLegacySourceKey(storedSourceKey) || IsAmbiguousLegacySourceKey(expectedSourceKey)) return false;
        return string.Equals(storedSourceKey, expectedSourceKey, StringComparison.Ordinal);
    }

    private static string ComputeBytesSha256(byte[] data)
        => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    internal static string ComputeEntriesSha256(IReadOnlyDictionary<string, DownloadOwnershipEntry> entries)
    {
        var canonical = entries
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new object[]
            {
                kv.Key,
                kv.Value.SourceKey ?? "",
                kv.Value.Confirmed,
                kv.Value.PreviousSourceKey ?? ""
            })
            .ToList();
        string json = JsonSerializer.Serialize(canonical, JsonOpts);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// P1-01 / P2-03: スキーマバージョン・世代・BaseSeq・StrictUntrackedExistingProtection・InitializationPending・EntriesSha256 を
    /// 一体で保護する決定論的 SHA-256。厳格保護設定や初期化状態の欠落・改ざんを確実に検知する。
    /// </summary>
    internal static string ComputePolicySha256(
        int schemaVersion,
        long generation,
        long baseSeq,
        bool strictUntrackedExistingProtection,
        bool initializationPending,
        string entriesSha256,
        bool requireWalHashChain = false)
    {
        string basePayload = $"{schemaVersion}|{generation}|{baseSeq}|{(strictUntrackedExistingProtection ? "1" : "0")}|{(initializationPending ? "1" : "0")}|{entriesSha256}";
        string payload = requireWalHashChain ? $"{basePayload}|1" : basePayload;
        return ComputeBytesSha256(Encoding.UTF8.GetBytes(payload));
    }

    internal static string ComputeWalGenesisHash(long generation, long baseSeq)
        => ComputeBytesSha256(Encoding.UTF8.GetBytes($"WAL_GENESIS|{generation}|{baseSeq}"));

    internal static string ComputeWalRecordChainHash(string prevHash, DownloadOwnershipWalRecord rec)
    {
        string payload = $"{prevHash}|{rec.G}|{rec.Seq}|{rec.Op}|{rec.K}|{rec.S}|{(rec.C ? "1" : "0")}|{rec.P ?? ""}";
        return ComputeBytesSha256(Encoding.UTF8.GetBytes(payload));
    }

    private static void ResetCachedWalPrefixHasher(byte[]? initialWalBytes = null)
    {
        try { _cachedWalPrefixHasher?.Dispose(); } catch { }
        _cachedWalPrefixHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (initialWalBytes != null && initialWalBytes.Length > 0)
        {
            _cachedWalPrefixHasher.AppendData(initialWalBytes);
        }
    }

    private static bool VerifyStreamPrefixMatchesCachedHash(FileStream fs, long prefixLength)
    {
        if (prefixLength <= 0) return true;
        if (_cachedWalPrefixHasher == null) return false;

        byte[] expectedHash = _cachedWalPrefixHasher.GetCurrentHash();
        using var checkHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        fs.Seek(0, SeekOrigin.Begin);
        byte[] chunk = new byte[Math.Min(16384, (int)Math.Min(prefixLength, int.MaxValue))];
        long remaining = prefixLength;
        while (remaining > 0)
        {
            int toRead = (int)Math.Min(chunk.Length, remaining);
            int r = fs.Read(chunk, 0, toRead);
            if (r == 0) return false;
            checkHasher.AppendData(chunk, 0, r);
            remaining -= r;
        }
        byte[] actualHash = checkHasher.GetHashAndReset();
        return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
    }

    internal static bool IsProtectedFtpdxSafetyFilePath(string localPath)
    {
        if (string.IsNullOrWhiteSpace(localPath)) return false;
        try
        {
            string normTarget = NormalizeLocalKey(localPath);
            string leaf = Path.GetFileName(normTarget);
            if (string.IsNullOrEmpty(leaf)) return false;

            bool isProtectedName =
                leaf.Equals("download_path_map.json", StringComparison.OrdinalIgnoreCase) ||
                leaf.Equals("download_path_map.wal", StringComparison.OrdinalIgnoreCase) ||
                leaf.Equals("download_path_map.gen", StringComparison.OrdinalIgnoreCase) ||
                leaf.StartsWith("download_path_map.", StringComparison.OrdinalIgnoreCase) ||
                leaf.Equals("recovery_journal.json", StringComparison.OrdinalIgnoreCase) ||
                leaf.Equals("recovery_journal.json.bak", StringComparison.OrdinalIgnoreCase) ||
                leaf.Equals("recovery_journal.gen", StringComparison.OrdinalIgnoreCase) ||
                leaf.StartsWith("recovery_journal.", StringComparison.OrdinalIgnoreCase);

            if (!isProtectedName) return false;

            string? rawParent = Path.GetDirectoryName(normTarget);
            if (string.IsNullOrEmpty(rawParent)) return false;
            string normParent = NormalizeLocalKey(rawParent);

            var protectedDirs = new List<string>
            {
                NormalizeLocalKey(PlatformServices.AppDataPaths.GetAppDataDirectory()),
                NormalizeLocalKey(BaseDirPath)
            };
            if (!string.IsNullOrWhiteSpace(UploadRecoveryJournal.JournalDirectoryOverride))
            {
                protectedDirs.Add(NormalizeLocalKey(UploadRecoveryJournal.JournalDirectoryOverride!));
            }

            return protectedDirs.Any(d => string.Equals(normParent, d, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    internal static void ValidateNotProtectedFtpdxSafetyFilePath(string localPath)
    {
        if (IsProtectedFtpdxSafetyFilePath(localPath))
        {
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"FTPDX 自身の安全管理ファイル({localPath})を通常ダウンロードで上書き・変更することはできません。別の保存先フォルダを指定してください。");
        }
    }

    private static bool PathExistsOrThrowIfInaccessible(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex)
        {
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"ダウンロード所有権マップ({path})へのアクセスに失敗しました（安全のため処理を中止します）: {ex.Message}",
                ex);
        }
    }

    private static (bool Exists, long Length, long WriteTicks) StatFileStrict(string path)
    {
        if (!PathExistsOrThrowIfInaccessible(path))
        {
            return (false, 0, 0);
        }
        var fi = new FileInfo(path);
        return (true, fi.Length, fi.LastWriteTimeUtc.Ticks);
    }

    private static void WriteBytesAtomicWithFlushStrict(string targetPath, byte[] bytes)
    {
        string? dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = Path.Combine(dir ?? ".", $"._ftpdx_map_{Guid.NewGuid():N}.ftpdxtmp");
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, targetPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    private static void WriteTextAtomicWithFlushStrict(string targetPath, string content)
        => WriteBytesAtomicWithFlushStrict(targetPath, new UTF8Encoding(false).GetBytes(content));

    private static void CreateLegacyBackupStrict(string sourcePath)
    {
        if (!File.Exists(sourcePath)) return;
        string backupPath = sourcePath + ".legacy.bak";
        string? dir = Path.GetDirectoryName(backupPath);
        string tmpBak = Path.Combine(dir ?? ".", $"._ftpdx_bak_{Guid.NewGuid():N}.ftpdxtmp");

        try
        {
            byte[] sourceBytes = File.ReadAllBytes(sourcePath);
            long sourceLen = sourceBytes.LongLength;
            string sourceSha = ComputeBytesSha256(sourceBytes);

            if (File.Exists(backupPath))
            {
                var existingInfo = new FileInfo(backupPath);
                if (existingInfo.Length == sourceLen)
                {
                    string existingSha = ComputeBytesSha256(File.ReadAllBytes(backupPath));
                    if (string.Equals(existingSha, sourceSha, StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                }
            }

            if (LegacyBackupCopyOverrideForTest != null)
            {
                LegacyBackupCopyOverrideForTest(sourcePath, tmpBak);
            }
            else
            {
                using (var fs = new FileStream(tmpBak, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    fs.Write(sourceBytes, 0, sourceBytes.Length);
                    fs.Flush(flushToDisk: true);
                }
            }

            if (!File.Exists(tmpBak))
            {
                throw new IOException($"Temporary backup file was not created: {tmpBak}");
            }
            byte[] tmpBytes = File.ReadAllBytes(tmpBak);
            if (tmpBytes.LongLength != sourceLen ||
                !string.Equals(ComputeBytesSha256(tmpBytes), sourceSha, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Backup integrity verification failed (size/SHA-256 mismatch) for '{sourcePath}'.");
            }

            File.Move(tmpBak, backupPath, overwrite: true);

            byte[] finalBytes = File.ReadAllBytes(backupPath);
            if (finalBytes.LongLength != sourceLen ||
                !string.Equals(ComputeBytesSha256(finalBytes), sourceSha, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Final backup integrity verification failed for '{backupPath}'.");
            }
        }
        catch (NonRetryableTransferException)
        {
            try { if (File.Exists(tmpBak)) File.Delete(tmpBak); } catch { }
            throw;
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tmpBak)) File.Delete(tmpBak); } catch { }
            InvalidateInMemoryCache();
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"旧形式の所有権データ({sourcePath})の移行前バックアップ作成または完全性検証に失敗したため移行を中止しました: {ex.Message}",
                ex);
        }
    }

    private readonly record struct GenSidecarInfo(
        bool Exists,
        long Generation,
        long BaseSeq,
        long LatestSeq,
        bool HasWal,
        bool IsLegacy3Field);

    private static GenSidecarInfo ReadGenSidecarStrictUnlocked()
    {
        string genPath = GenFilePath;
        if (!PathExistsOrThrowIfInaccessible(genPath))
        {
            return new GenSidecarInfo(false, 0, 0, 0, false, false);
        }
        try
        {
            string raw = File.ReadAllText(genPath, Encoding.UTF8).Trim();
            string[] parts = raw.Split('|');
            if (parts.Length == 4)
            {
                if (!long.TryParse(parts[0], out long g) || g < 1 ||
                    !long.TryParse(parts[1], out long bSeq) || bSeq < 0 ||
                    !long.TryParse(parts[2], out long lSeq) || lSeq < bSeq ||
                    (parts[3] != "0" && parts[3] != "1"))
                {
                    throw new InvalidDataException($"Invalid sidecar content: '{raw}'");
                }
                return new GenSidecarInfo(true, g, bSeq, lSeq, parts[3] == "1", IsLegacy3Field: false);
            }
            if (parts.Length == 3)
            {
                if (!long.TryParse(parts[0], out long g) || g < 1 ||
                    !long.TryParse(parts[1], out long bSeq) || bSeq < 0 ||
                    (parts[2] != "0" && parts[2] != "1"))
                {
                    throw new InvalidDataException($"Invalid v0.7.16 sidecar content: '{raw}'");
                }
                return new GenSidecarInfo(true, g, bSeq, bSeq, parts[2] == "1", IsLegacy3Field: true);
            }
            throw new InvalidDataException($"Invalid sidecar content: '{raw}'");
        }
        catch (NonRetryableTransferException)
        {
            throw;
        }
        catch (Exception ex)
        {
            string corruptGen = $"{genPath}.corrupt.{DateTime.Now:yyyyMMddHHmmss}";
            try { File.Copy(genPath, corruptGen, overwrite: true); } catch { }
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"ダウンロード所有権世代ファイル({genPath})が破損しているため安全停止しました: {ex.Message}",
                ex);
        }
    }

    private static void WriteGenSidecarStrictUnlocked(long generation, long baseSeq, long latestSeq, bool hasWal)
    {
        string genPath = GenFilePath;
        try
        {
            WriteTextAtomicWithFlushStrict(genPath, $"{generation}|{baseSeq}|{latestSeq}|{(hasWal ? "1" : "0")}\n");
            var st = StatFileStrict(genPath);
            _cachedGenExists = st.Exists;
            _cachedGenLength = st.Length;
            _cachedGenWriteTicks = st.WriteTicks;
            _cachedHasWalMarker = hasWal;
        }
        catch (Exception ex)
        {
            InvalidateInMemoryCache();
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"ダウンロード所有権世代ファイル({genPath})の保存に失敗しました: {ex.Message}",
                ex);
        }
    }

    internal static IDisposable? AcquireCrossProcessLockHandleForTest(TimeSpan timeout)
        => PlatformServices.CrossProcessLock.TryAcquireHandle(GetMutexName(), BaseDirPath, timeout);

    private static T ExecuteWithLockStrict<T>(Func<T> action)
    {
        string mutexName = GetMutexName();
        TimeSpan waitTimeout = LockTimeoutOverride ?? TimeSpan.FromSeconds(10);
        return PlatformServices.CrossProcessLock.ExecuteWithLock(
            mutexName,
            BaseDirPath,
            waitTimeout,
            $"ダウンロード所有権マップのプロセス間ロックを {waitTimeout.TotalSeconds:0.#} 秒以内に取得できませんでした（既存ファイル保護のため上書きを中止しました）。",
            action);
    }

    /// <summary>
    /// P1-01 (v0.9.3): v0.9.0 が download_path_map.json / WAL へ保存した旧形式 S3 (5フィールド) /
    /// WebDAV (4フィールド) の SourceKey を検出し、新形式の正規 SourceKey へ無損失・冪等移行する。
    /// </summary>
    internal static bool TryMigrateLegacyV090MultiProtocolSourceKey(string? rawSourceKey, out string migratedSourceKey)
    {
        migratedSourceKey = rawSourceKey ?? "";
        if (!TrySplitSourceKey(rawSourceKey, out string rk, out string remotePath))
        {
            return false;
        }
        if (!UploadRecoveryJournal.TryParseLegacyV090MultiProtocolResourceKey(rk, out string newRk, out string pathPrefix, out _))
        {
            return false;
        }
        string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
        string expandedPath = string.IsNullOrEmpty(pathPrefix) || pathPrefix == "/"
            ? exact
            : (exact == "/" ? pathPrefix : $"{pathPrefix}{exact}");
        migratedSourceKey = BuildSourceKey(newRk, expandedPath);
        return !string.Equals(migratedSourceKey, rawSourceKey, StringComparison.Ordinal);
    }

    private static Dictionary<string, DownloadOwnershipEntry> CanonicalizeEntriesSafely(
        IReadOnlyDictionary<string, DownloadOwnershipEntry> sourceEntries,
        out bool anyKeyChanged)
    {
        anyKeyChanged = false;
        var result = new Dictionary<string, DownloadOwnershipEntry>(sourceEntries.Count, StringComparer.OrdinalIgnoreCase);

        foreach (var kv in sourceEntries)
        {
            string rawKey = kv.Key;
            string srcKey = kv.Value.SourceKey;
            if (TryMigrateLegacyV090MultiProtocolSourceKey(srcKey, out string migratedSrc))
            {
                srcKey = migratedSrc;
                anyKeyChanged = true;
            }
            string prevSrcKey = kv.Value.PreviousSourceKey;
            if (TryMigrateLegacyV090MultiProtocolSourceKey(prevSrcKey, out string migratedPrev))
            {
                prevSrcKey = migratedPrev;
                anyKeyChanged = true;
            }
            var incoming = new DownloadOwnershipEntry
            {
                SourceKey = srcKey,
                Confirmed = kv.Value.Confirmed,
                PreviousSourceKey = prevSrcKey
            };

            string canonKey;
            try
            {
                canonKey = NormalizeLocalKey(rawKey);
            }
            catch
            {
                canonKey = rawKey;
            }

            if (!string.Equals(canonKey, rawKey, StringComparison.OrdinalIgnoreCase))
            {
                anyKeyChanged = true;
            }

            if (result.TryGetValue(canonKey, out var existing))
            {
                anyKeyChanged = true;
                if (string.Equals(existing.SourceKey, incoming.SourceKey, StringComparison.Ordinal))
                {
                    result[canonKey] = new DownloadOwnershipEntry
                    {
                        SourceKey = existing.SourceKey,
                        Confirmed = existing.Confirmed && incoming.Confirmed,
                        PreviousSourceKey = incoming.PreviousSourceKey
                    };
                }
                else
                {
                    string mergedConflictKey = existing.SourceKey.StartsWith(ConflictOwnerPrefix, StringComparison.Ordinal)
                        ? (existing.SourceKey.Contains(incoming.SourceKey, StringComparison.Ordinal)
                            ? existing.SourceKey
                            : $"{existing.SourceKey}|{incoming.SourceKey}")
                        : $"{ConflictOwnerPrefix}{existing.SourceKey}|{incoming.SourceKey}";

                    result[canonKey] = new DownloadOwnershipEntry
                    {
                        SourceKey = mergedConflictKey,
                        Confirmed = false,
                        PreviousSourceKey = existing.SourceKey
                    };
                }
            }
            else
            {
                result[canonKey] = incoming;
            }
        }

        return result;
    }

    private static void ParseEntriesObjectRawStrict(JsonElement entriesObj, Dictionary<string, DownloadOwnershipEntry> target)
    {
        foreach (var prop in entriesObj.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.String)
            {
                string val = prop.Value.GetString() ?? "";
                if (string.IsNullOrWhiteSpace(val))
                {
                    throw new InvalidDataException($"Empty legacy ownership value for '{prop.Name}'.");
                }
                target[prop.Name] = new DownloadOwnershipEntry
                {
                    SourceKey = val,
                    Confirmed = false
                };
            }
            else if (prop.Value.ValueKind == JsonValueKind.Object)
            {
                if (!prop.Value.TryGetProperty("Confirmed", out var confProp) ||
                    confProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    throw new InvalidDataException($"Missing or invalid 'Confirmed' field for '{prop.Name}'.");
                }
                var parsed = JsonSerializer.Deserialize<DownloadOwnershipEntry>(prop.Value.GetRawText(), JsonOpts);
                if (parsed == null || string.IsNullOrWhiteSpace(parsed.SourceKey))
                {
                    throw new InvalidDataException($"Invalid ownership entry for '{prop.Name}'.");
                }
                parsed.Confirmed = confProp.GetBoolean();
                target[prop.Name] = parsed;
            }
            else
            {
                throw new InvalidDataException($"Unexpected JSON value kind for '{prop.Name}'.");
            }
        }
    }

    private static void ApplyLegacyV0715WalRawStrict(
        Dictionary<string, DownloadOwnershipEntry> target,
        byte[] walBytes,
        string walPath)
    {
        if (walBytes.Length == 0) return;
        if (walBytes[^1] != (byte)'\n')
        {
            throw new InvalidDataException($"Legacy WAL file '{walPath}' is truncated (missing trailing newline).");
        }

        string walText = Encoding.UTF8.GetString(walBytes);
        using var sr = new StringReader(walText);
        string? line;
        while ((line = sr.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var rec = JsonSerializer.Deserialize<DownloadOwnershipWalRecord>(line, JsonOpts);
            if (rec == null || string.IsNullOrWhiteSpace(rec.K) || rec.Op is not ("S" or "D"))
            {
                throw new InvalidDataException($"Invalid legacy WAL record in '{walPath}'.");
            }
            if (rec.G != 0 || rec.Seq != 0)
            {
                throw new InvalidDataException($"Unexpected generation/sequence ({rec.G}/{rec.Seq}) in legacy WAL '{walPath}'.");
            }

            if (rec.Op == "D")
            {
                target.Remove(rec.K);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(rec.S))
                {
                    throw new InvalidDataException($"Empty SourceKey in legacy WAL record for '{rec.K}'.");
                }
                target[rec.K] = new DownloadOwnershipEntry
                {
                    SourceKey = rec.S,
                    Confirmed = rec.C,
                    PreviousSourceKey = rec.P ?? ""
                };
            }
        }
    }

    private static bool LooksLikeLegacyV0715Wal(byte[] walBytes)
    {
        if (walBytes.Length == 0 || walBytes[^1] != (byte)'\n') return false;
        try
        {
            string text = Encoding.UTF8.GetString(walBytes);
            using var sr = new StringReader(text);
            string? line;
            bool anyRecord = false;
            while ((line = sr.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
                if (doc.RootElement.TryGetProperty("G", out var gp) && gp.ValueKind == JsonValueKind.Number && gp.GetInt64() != 0) return false;
                if (doc.RootElement.TryGetProperty("Seq", out var sp) && sp.ValueKind == JsonValueKind.Number && sp.GetInt64() != 0) return false;
                if (!doc.RootElement.TryGetProperty("Op", out _) || !doc.RootElement.TryGetProperty("K", out _)) return false;
                anyRecord = true;
            }
            return anyRecord;
        }
        catch
        {
            return false;
        }
    }

    private static void ApplyWalBytesStrict(
        DownloadOwnershipIndex index,
        byte[] walBytes,
        string walPath,
        long expectedGen,
        ref long currentSeq,
        ref int lineCount,
        ref string currentChainHash,
        ref bool seenChainedRecord,
        ref bool sawAnyUnchainedRecord)
    {
        if (walBytes.Length == 0) return;

        if (walBytes[^1] != (byte)'\n')
        {
            throw new InvalidDataException($"WAL file '{walPath}' is truncated (missing trailing newline).");
        }

        string walText = Encoding.UTF8.GetString(walBytes);
        using var sr = new StringReader(walText);
        string? line;
        while ((line = sr.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var rec = JsonSerializer.Deserialize<DownloadOwnershipWalRecord>(line, JsonOpts);
            if (rec == null || string.IsNullOrWhiteSpace(rec.K) || rec.Op is not ("S" or "D"))
            {
                throw new InvalidDataException($"Invalid WAL record in '{walPath}'.");
            }
            if (rec.G != expectedGen)
            {
                throw new InvalidDataException($"WAL generation mismatch in '{walPath}' (expected {expectedGen}, got {rec.G}).");
            }
            long expectedSeq = currentSeq + 1;
            if (rec.Seq != expectedSeq)
            {
                throw new InvalidDataException($"WAL sequence gap/mismatch in '{walPath}' (expected {expectedSeq}, got {rec.Seq}).");
            }

            // P2-05: 一度でもハッシュ連鎖レコードが出現した後は、ハッシュ項目のない旧形式レコードへの逆行を一切許可しない
            bool hasChainFields = !string.IsNullOrEmpty(rec.H) || !string.IsNullOrEmpty(rec.PrevH);
            if (hasChainFields)
            {
                if (string.IsNullOrEmpty(rec.PrevH) || string.IsNullOrEmpty(rec.H))
                {
                    throw new InvalidDataException($"Incomplete WAL chain hash fields at Seq={rec.Seq} in '{walPath}'.");
                }
                if (!string.Equals(rec.PrevH, currentChainHash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"WAL chain PrevH mismatch at Seq={rec.Seq} in '{walPath}' (previous WAL records altered or substituted).");
                }
                string expectedH = ComputeWalRecordChainHash(rec.PrevH, rec);
                if (!string.Equals(rec.H, expectedH, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"WAL chain hash mismatch at Seq={rec.Seq} in '{walPath}'.");
                }
                currentChainHash = rec.H;
                seenChainedRecord = true;
            }
            else
            {
                if (seenChainedRecord)
                {
                    throw new InvalidDataException($"Unchained WAL record at Seq={rec.Seq} is forbidden after hash-chained records in '{walPath}' (possible tail tampering).");
                }
                sawAnyUnchainedRecord = true;
                currentChainHash = ComputeWalRecordChainHash(currentChainHash, rec);
            }

            if (rec.Op == "D")
            {
                index.RemoveEntry(rec.K);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(rec.S))
                {
                    throw new InvalidDataException($"Empty SourceKey in WAL record for '{rec.K}'.");
                }
                index.SetEntry(rec.K, new DownloadOwnershipEntry
                {
                    SourceKey = rec.S,
                    Confirmed = rec.C,
                    PreviousSourceKey = rec.P ?? ""
                });
            }
            currentSeq = rec.Seq;
            lineCount++;
        }
    }

    private static bool IsAlreadyCompactedPreviousGenerationWal(byte[] walBytes, long baseGen, long baseSeq)
    {
        if (walBytes.Length == 0 || baseGen <= 1 || walBytes[^1] != (byte)'\n') return false;
        try
        {
            string text = Encoding.UTF8.GetString(walBytes);
            using var sr = new StringReader(text);
            string? line;
            bool anyRecord = false;
            while ((line = sr.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var rec = JsonSerializer.Deserialize<DownloadOwnershipWalRecord>(line, JsonOpts);
                if (rec == null || rec.G != baseGen - 1 || rec.Seq <= 0 || rec.Seq > baseSeq)
                {
                    return false;
                }
                anyRecord = true;
            }
            return anyRecord;
        }
        catch
        {
            return false;
        }
    }

    private static bool VerifyBaseOnlyLegacyMigrationCrashMatch(
        string mapPath,
        string expectedLegacyBaseSha256,
        Dictionary<string, DownloadOwnershipEntry> currentMigratedEntries)
    {
        try
        {
            string bakPath = mapPath + ".legacy.bak";
            if (!File.Exists(bakPath)) return false;

            byte[] bakBytes = File.ReadAllBytes(bakPath);
            if (!string.Equals(ComputeBytesSha256(bakBytes), expectedLegacyBaseSha256, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            using var jdoc = JsonDocument.Parse(Encoding.UTF8.GetString(bakBytes));
            if (jdoc.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (jdoc.RootElement.TryGetProperty("SchemaVersion", out _)) return false;

            var parsedBak = new Dictionary<string, DownloadOwnershipEntry>(StringComparer.OrdinalIgnoreCase);
            ParseEntriesObjectRawStrict(jdoc.RootElement, parsedBak);
            var canonicalBak = CanonicalizeEntriesSafely(parsedBak, out _);

            return string.Equals(
                ComputeEntriesSha256(canonicalBak),
                ComputeEntriesSha256(currentMigratedEntries),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void WriteCurrentSchemaBaseFileStrictUnlocked(
        long generation,
        long baseSeq,
        Dictionary<string, DownloadOwnershipEntry> entries,
        bool countAsCompaction,
        string migratedLegacyBaseSha256 = "",
        string migratedLegacyWalSha256 = "",
        bool strictUntrackedExistingProtection = false,
        bool initializationPending = false,
        bool requireWalHashChain = true)
    {
        string p = MapFilePath;
        string entriesSha = ComputeEntriesSha256(entries);
        string policySha = ComputePolicySha256(
            DownloadOwnershipBaseDocument.CurrentSchemaVersion,
            generation,
            baseSeq,
            strictUntrackedExistingProtection,
            initializationPending,
            entriesSha,
            requireWalHashChain);

        var doc = new DownloadOwnershipBaseDocument
        {
            SchemaVersion = DownloadOwnershipBaseDocument.CurrentSchemaVersion,
            Generation = generation,
            BaseSeq = baseSeq,
            EntriesSha256 = entriesSha,
            PolicySha256 = policySha,
            MigratedLegacyBaseSha256 = initializationPending ? (migratedLegacyBaseSha256 ?? "") : "",
            MigratedLegacyWalSha256 = initializationPending ? (migratedLegacyWalSha256 ?? "") : "",
            StrictUntrackedExistingProtection = strictUntrackedExistingProtection,
            InitializationPending = initializationPending,
            RequireWalHashChain = requireWalHashChain,
            Entries = entries
        };
        try
        {
            WriteTextAtomicWithFlushStrict(p, JsonSerializer.Serialize(doc, JsonOpts));
            if (countAsCompaction) Interlocked.Increment(ref _fullBaseSaveCount);
            else Interlocked.Increment(ref _initialSchemaSaveCount);
        }
        catch (Exception ex)
        {
            InvalidateInMemoryCache();
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"ダウンロード所有権マップ({p})の保存に失敗しました（既存ファイル保護のため操作を中止します）: {ex.Message}",
                ex);
        }
    }

    private static bool TryDeleteStaleWalFile(string walPath)
    {
        if (!File.Exists(walPath)) return true;
        try
        {
            File.Delete(walPath);
            return !File.Exists(walPath);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// P2-04: 旧世代 WAL が残存している間は、WAL 追記・コンパクション・NAS 再正規化のすべての世代変更操作前に
    /// 必ず旧 WAL の清掃を試み、削除できない場合は共通ガードとして安全停止する。
    /// </summary>
    private static bool TryClearStaleWalBeforeGenerationMutationUnlocked()
    {
        string wal = WalFilePath;
        bool hadPendingStaleWal = _cachedStaleWalBlocksAppend || (!_cachedHasWalMarker && _cachedWalLineCount == 0 && File.Exists(wal));
        if (hadPendingStaleWal)
        {
            if (!TryDeleteStaleWalFile(wal))
            {
                _cachedStaleWalBlocksAppend = true;
                return false;
            }
            _cachedStaleWalBlocksAppend = false;
            var clearedStat = StatFileStrict(wal);
            _cachedWalExists = clearedStat.Exists;
            _cachedWalLength = clearedStat.Length;
            _cachedWalWriteTicks = clearedStat.WriteTicks;
        }

        // P2-07: 旧WALの遅延清掃が完了した時点で InitializationPending=true が残っている場合、
        // 新規WAL追記や通常運用を許可する前に必ず InitializationPending=false（移行一時ハッシュ消去）を永続確定する
        if (_cachedInitializationPending && _cachedIndex != null)
        {
            WriteCurrentSchemaBaseFileStrictUnlocked(
                _cachedGeneration,
                _cachedBaseSeq,
                _cachedIndex.Entries,
                countAsCompaction: false,
                strictUntrackedExistingProtection: _cachedStrictUntrackedProtection,
                initializationPending: false,
                requireWalHashChain: true);
            _cachedInitializationPending = false;
            _cachedRequireWalHashChain = true;
            _cachedWalChainedMode = true;
            var baseStat = StatFileStrict(MapFilePath);
            _cachedBaseExists = baseStat.Exists;
            _cachedBaseLength = baseStat.Length;
            _cachedBaseWriteTicks = baseStat.WriteTicks;
        }

        return true;
    }

    private static void EnsureNoStaleWalBlocksGenerationMutationUnlocked(string operationLabel)
    {
        if (!TryClearStaleWalBeforeGenerationMutationUnlocked())
        {
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"前世代のダウンロード所有権WAL({WalFilePath})を削除できないため、世代不整合を防ぐ目的で「{operationLabel}」を停止しました。ロック解除後に再実行してください。");
        }
    }

    private static DownloadOwnershipIndex LoadBaseAndWalFullUnlocked()
    {
        Interlocked.Increment(ref _diskLoadCount);
        string p = MapFilePath;
        string wal = WalFilePath;
        string genPath = GenFilePath;

        var sidecar = ReadGenSidecarStrictUnlocked();
        var baseStat = StatFileStrict(p);
        var walStat = StatFileStrict(wal);
        var genStat = StatFileStrict(genPath);

        bool isV0716PreCompactionCandidate =
            sidecar.Exists && sidecar.IsLegacy3Field && sidecar.Generation == 1 && sidecar.BaseSeq == 0;

        if (sidecar.Exists && !baseStat.Exists && !isV0716PreCompactionCandidate)
        {
            InvalidateInMemoryCache();
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"ダウンロード所有権マップ({p})が消失しています（世代サイドカーは第{sidecar.Generation}世代を記録）。既存ファイル保護のため停止しました。");
        }

        var rawEntries = new Dictionary<string, DownloadOwnershipEntry>(StringComparer.OrdinalIgnoreCase);
        long baseGen = 1;
        long baseSeq = 0;
        int parsedSchemaVersion = 0;
        bool isStructuredBase = false;
        bool needsSchemaUpgradeSave = false;
        bool strictUntrackedProtection = false;
        bool initializationPending = false;
        bool requireWalHashChain = false;
        string migratedLegacyBaseSha = "";
        string migratedLegacyWalSha = "";
        string currentLegacyBaseFileSha = "";

        if (baseStat.Exists)
        {
            try
            {
                byte[] baseFileBytes = File.ReadAllBytes(p);
                string json = Encoding.UTF8.GetString(baseFileBytes);
                if (string.IsNullOrWhiteSpace(json))
                {
                    throw new InvalidDataException("Download ownership map file is empty.");
                }

                using var jdoc = JsonDocument.Parse(json);
                if (jdoc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidDataException("Download ownership map root is not a JSON object.");
                }

                if (jdoc.RootElement.TryGetProperty("SchemaVersion", out var verProp))
                {
                    if (verProp.ValueKind != JsonValueKind.Number)
                    {
                        throw new InvalidDataException($"Invalid ownership map SchemaVersion: {verProp}");
                    }
                    parsedSchemaVersion = verProp.GetInt32();
                    if (parsedSchemaVersion is not (2 or DownloadOwnershipBaseDocument.CurrentSchemaVersion))
                    {
                        throw new InvalidDataException($"Unsupported ownership map SchemaVersion: {parsedSchemaVersion}");
                    }
                    if (!jdoc.RootElement.TryGetProperty("Generation", out var genProp) || genProp.ValueKind != JsonValueKind.Number || genProp.GetInt64() < 1 ||
                        !jdoc.RootElement.TryGetProperty("BaseSeq", out var seqProp) || seqProp.ValueKind != JsonValueKind.Number || seqProp.GetInt64() < 0 ||
                        !jdoc.RootElement.TryGetProperty("Entries", out var entriesProp) || entriesProp.ValueKind != JsonValueKind.Object)
                    {
                        throw new InvalidDataException($"SchemaVersion={parsedSchemaVersion} ownership map is missing required Generation/BaseSeq/Entries.");
                    }

                    baseGen = genProp.GetInt64();
                    baseSeq = seqProp.GetInt64();
                    if (jdoc.RootElement.TryGetProperty("MigratedLegacyBaseSha256", out var migBaseProp) &&
                        migBaseProp.ValueKind == JsonValueKind.String)
                    {
                        migratedLegacyBaseSha = migBaseProp.GetString() ?? "";
                    }
                    if (jdoc.RootElement.TryGetProperty("MigratedLegacyWalSha256", out var migProp) &&
                        migProp.ValueKind == JsonValueKind.String)
                    {
                        migratedLegacyWalSha = migProp.GetString() ?? "";
                    }

                    isStructuredBase = true;
                    ParseEntriesObjectRawStrict(entriesProp, rawEntries);
                    string computedEntriesSha = ComputeEntriesSha256(rawEntries);

                    if (parsedSchemaVersion == DownloadOwnershipBaseDocument.CurrentSchemaVersion)
                    {
                        // P1-01 / P2-03: SchemaVersion=3 では StrictUntrackedExistingProtection・InitializationPending・EntriesSha256・PolicySha256 をすべて必須検証
                        if (!jdoc.RootElement.TryGetProperty("StrictUntrackedExistingProtection", out var strictProp) ||
                            strictProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        {
                            throw new InvalidDataException("Missing or invalid required 'StrictUntrackedExistingProtection' in SchemaVersion=3 ownership map.");
                        }
                        if (!jdoc.RootElement.TryGetProperty("InitializationPending", out var initProp) ||
                            initProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        {
                            throw new InvalidDataException("Missing or invalid required 'InitializationPending' in SchemaVersion=3 ownership map.");
                        }
                        if (!jdoc.RootElement.TryGetProperty("EntriesSha256", out var hashProp) ||
                            hashProp.ValueKind != JsonValueKind.String ||
                            string.IsNullOrWhiteSpace(hashProp.GetString()))
                        {
                            throw new InvalidDataException("Missing required EntriesSha256 in SchemaVersion=3 ownership map.");
                        }
                        string storedEntriesSha = hashProp.GetString()!;
                        if (storedEntriesSha.Length != 64 || !storedEntriesSha.All(c => Uri.IsHexDigit(c)) ||
                            !string.Equals(storedEntriesSha, computedEntriesSha, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidDataException("EntriesSha256 mismatch in SchemaVersion=3 ownership map.");
                        }

                        strictUntrackedProtection = strictProp.GetBoolean();
                        initializationPending = initProp.GetBoolean();
                        if (jdoc.RootElement.TryGetProperty("RequireWalHashChain", out var reqChainProp))
                        {
                            if (reqChainProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                            {
                                throw new InvalidDataException("Invalid 'RequireWalHashChain' in SchemaVersion=3 ownership map.");
                            }
                            requireWalHashChain = reqChainProp.GetBoolean();
                        }

                        if (!jdoc.RootElement.TryGetProperty("PolicySha256", out var policyProp) ||
                            policyProp.ValueKind != JsonValueKind.String ||
                            string.IsNullOrWhiteSpace(policyProp.GetString()))
                        {
                            throw new InvalidDataException("Missing required PolicySha256 in SchemaVersion=3 ownership map.");
                        }
                        string storedPolicySha = policyProp.GetString()!;
                        string expectedPolicySha = ComputePolicySha256(
                            parsedSchemaVersion, baseGen, baseSeq, strictUntrackedProtection, initializationPending, computedEntriesSha, requireWalHashChain);
                        if (storedPolicySha.Length != 64 ||
                            !string.Equals(storedPolicySha, expectedPolicySha, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidDataException("PolicySha256 mismatch in SchemaVersion=3 ownership map (policy or metadata altered).");
                        }
                    }
                    else
                    {
                        // SchemaVersion=2 (v0.7.16〜v0.7.19 互換読み込み -> SchemaVersion=3 へ安全昇格)
                        if (jdoc.RootElement.TryGetProperty("StrictUntrackedExistingProtection", out var strictProp) &&
                            strictProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        {
                            strictUntrackedProtection = strictProp.GetBoolean();
                        }

                        bool hasHashProp = jdoc.RootElement.TryGetProperty("EntriesSha256", out var hashProp) &&
                                           hashProp.ValueKind == JsonValueKind.String &&
                                           !string.IsNullOrWhiteSpace(hashProp.GetString());
                        if (hasHashProp)
                        {
                            string storedHash = hashProp.GetString()!;
                            if (storedHash.Length != 64 || !storedHash.All(c => Uri.IsHexDigit(c)))
                            {
                                throw new InvalidDataException("Invalid EntriesSha256 format in ownership map.");
                            }
                            if (!string.Equals(storedHash, computedEntriesSha, StringComparison.OrdinalIgnoreCase))
                            {
                                throw new InvalidDataException("EntriesSha256 mismatch in ownership map (base entries altered or truncated).");
                            }
                        }
                        else if (!(sidecar.Exists && sidecar.IsLegacy3Field))
                        {
                            throw new InvalidDataException("Missing required EntriesSha256 in SchemaVersion=2 ownership map.");
                        }

                        // P1-03: SchemaVersion=2(v0.7.18〜v0.7.22) に移行用ハッシュ(MigratedLegacy*Sha256)が残っている場合、
                        // 「正常移行完了」と「旧版のサイドカー先書き・旧WAL削除後の途中強制終了(厳格保護未永続)」を
                        // 旧データだけでは確実に判別できないため、サイドカー・旧WALの有無にかかわらず厳格保護を有効化する
                        bool hasLegacyMigrationHash =
                            !string.IsNullOrEmpty(migratedLegacyBaseSha) || !string.IsNullOrEmpty(migratedLegacyWalSha);
                        if (hasLegacyMigrationHash)
                        {
                            strictUntrackedProtection = true;
                        }
                        initializationPending = !sidecar.Exists && hasLegacyMigrationHash;
                        needsSchemaUpgradeSave = true;
                    }
                }
                else
                {
                    if (sidecar.Exists && !isV0716PreCompactionCandidate)
                    {
                        throw new InvalidDataException(
                            $"旧形式の所有権マップが検出されましたが、世代サイドカーは第{sidecar.Generation}世代を記録しています（旧バージョンの混在起動による整合性崩れを検知）。");
                    }
                    currentLegacyBaseFileSha = ComputeBytesSha256(baseFileBytes);
                    ParseEntriesObjectRawStrict(jdoc.RootElement, rawEntries);
                }
            }
            catch (NonRetryableTransferException)
            {
                throw;
            }
            catch (Exception ex)
            {
                InvalidateInMemoryCache();
                string corruptCopy = $"{p}.corrupt.{DateTime.Now:yyyyMMddHHmmss}";
                try { File.Copy(p, corruptCopy, overwrite: true); } catch { }
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"ダウンロード所有権マップ({p})が破損または保護ポリシー不整合を検知したため安全停止しました。\n退避先: {corruptCopy}\n原因: {ex.Message}",
                    ex);
            }
        }

        // =========================================================
        // 統一旧版移行パイプライン (v0.7.12〜v0.7.15 & v0.7.16 初回コンパクション前)
        // =========================================================
        bool shouldRunLegacyMigration = !isStructuredBase && (
            (!sidecar.Exists && (baseStat.Exists || (walStat.Exists && walStat.Length > 0))) ||
            isV0716PreCompactionCandidate);

        if (shouldRunLegacyMigration)
        {
            if (isV0716PreCompactionCandidate && sidecar.HasWal && (!walStat.Exists || walStat.Length == 0))
            {
                InvalidateInMemoryCache();
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"v0.7.16 旧形式の所有権WAL({wal})が欠落または0バイトのため移行を安全停止しました。");
            }

            bool hadLegacyWal = walStat.Exists && walStat.Length > 0;
            string walSha = "";
            long migratedGen = isV0716PreCompactionCandidate ? 2 : 1;
            long migratedSeq = 0;

            bool migratedWithStrictUntrackedProtection = !baseStat.Exists && hadLegacyWal;

            if (hadLegacyWal)
            {
                try
                {
                    byte[] walBytes = File.ReadAllBytes(wal);
                    walSha = ComputeBytesSha256(walBytes);

                    if (isV0716PreCompactionCandidate)
                    {
                        var rawIdx = DownloadOwnershipIndex.BuildFrom(rawEntries);
                        long seq = 0;
                        int lines = 0;
                        string legChain = ComputeWalGenesisHash(1, 0);
                        bool legChained = false;
                        bool legUnchained = false;
                        ApplyWalBytesStrict(rawIdx, walBytes, wal, expectedGen: 1, ref seq, ref lines, ref legChain, ref legChained, ref legUnchained);
                        migratedSeq = seq;
                    }
                    else
                    {
                        if (!LooksLikeLegacyV0715Wal(walBytes))
                        {
                            throw new InvalidDataException($"Unsupported or corrupt legacy WAL '{wal}'.");
                        }
                        ApplyLegacyV0715WalRawStrict(rawEntries, walBytes, wal);
                    }
                }
                catch (NonRetryableTransferException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    InvalidateInMemoryCache();
                    string corruptWal = $"{wal}.corrupt.{DateTime.Now:yyyyMMddHHmmss}";
                    try { File.Copy(wal, corruptWal, overwrite: true); } catch { }
                    throw new NonRetryableTransferException(
                        SafeUploadOutcome.RecoveryRequired,
                        $"旧形式ダウンロード所有権WAL({wal})の移行に失敗したため安全停止しました。\n退避先: {corruptWal}\n原因: {ex.Message}",
                        ex);
                }
            }

            var canonicalEntries = CanonicalizeEntriesSafely(rawEntries, out _);

            if (baseStat.Exists) CreateLegacyBackupStrict(p);
            if (hadLegacyWal) CreateLegacyBackupStrict(wal);
            if (sidecar.Exists) CreateLegacyBackupStrict(genPath);

            // Step 1: 移行中マーク(InitializationPending=true)付きで新ベースJSON保存
            WriteCurrentSchemaBaseFileStrictUnlocked(
                migratedGen,
                migratedSeq,
                canonicalEntries,
                countAsCompaction: false,
                migratedLegacyBaseSha256: currentLegacyBaseFileSha,
                migratedLegacyWalSha256: walSha,
                strictUntrackedExistingProtection: migratedWithStrictUntrackedProtection,
                initializationPending: true);

            // Step 2: 4項目 .gen サイドカー保存
            WriteGenSidecarStrictUnlocked(migratedGen, migratedSeq, migratedSeq, hasWal: false);

            // Step 3: 旧WAL清掃 -> 清掃完了時のみ移行完了確定(InitializationPending=false, 移行一時ハッシュ消去)
            bool staleWalRemains = hadLegacyWal && !TryDeleteStaleWalFile(wal);
            if (!staleWalRemains)
            {
                WriteCurrentSchemaBaseFileStrictUnlocked(
                    migratedGen,
                    migratedSeq,
                    canonicalEntries,
                    countAsCompaction: false,
                    strictUntrackedExistingProtection: migratedWithStrictUntrackedProtection,
                    initializationPending: false);
            }

            baseStat = StatFileStrict(p);
            walStat = StatFileStrict(wal);
            genStat = StatFileStrict(genPath);

            var migratedIndex = DownloadOwnershipIndex.BuildFrom(canonicalEntries, migratedWithStrictUntrackedProtection);
            _cachedMapPath = p;
            _cachedBaseExists = baseStat.Exists;
            _cachedBaseLength = baseStat.Length;
            _cachedBaseWriteTicks = baseStat.WriteTicks;
            _cachedWalExists = walStat.Exists;
            _cachedWalLength = walStat.Length;
            _cachedWalWriteTicks = walStat.WriteTicks;
            _cachedGenExists = genStat.Exists;
            _cachedGenLength = genStat.Length;
            _cachedGenWriteTicks = genStat.WriteTicks;
            _cachedWalLineCount = 0;
            _cachedGeneration = migratedGen;
            _cachedBaseSeq = migratedSeq;
            _cachedCurrentSeq = migratedSeq;
            _cachedHasWalMarker = false;
            _cachedStaleWalBlocksAppend = staleWalRemains;
            _cachedStrictUntrackedProtection = migratedWithStrictUntrackedProtection;
            _cachedInitializationPending = staleWalRemains;
            _cachedWalChainHash = ComputeWalGenesisHash(migratedGen, migratedSeq);
            _cachedWalChainedMode = true;
            _cachedRequireWalHashChain = true;
            ResetCachedWalPrefixHasher(null);
            _cachedIndex = migratedIndex;
            return migratedIndex;
        }

        // =========================================================
        // P2-03: ベースJSON存在時の .gen サイドカー欠落判定
        // ・InitializationPending == true の移行・初回初期化途中の中断のみ再開を許可し、
        //   完了済み(InitializationPending == false)の通常運用状態では無条件フェイルクローズ停止する
        // =========================================================
        if (isStructuredBase && !sidecar.Exists)
        {
            bool recoveredFromInitCrash = false;
            bool staleAfterCrash = false;

            if (initializationPending)
            {
                if (walStat.Exists && walStat.Length > 0 && !string.IsNullOrEmpty(migratedLegacyWalSha))
                {
                    byte[] walBytes = File.ReadAllBytes(wal);
                    if (string.Equals(ComputeBytesSha256(walBytes), migratedLegacyWalSha, StringComparison.OrdinalIgnoreCase))
                    {
                        // P1-01: サイドカー保存や旧WAL削除より「先に」厳格保護有効＋InitializationPending=true の SchemaVersion=3 を永続化し、
                        // どの段階で強制終了しても厳格保護設定が絶対に失われないようにする
                        if (parsedSchemaVersion == 2)
                        {
                            strictUntrackedProtection = true;
                        }
                        WriteCurrentSchemaBaseFileStrictUnlocked(
                            baseGen, baseSeq, rawEntries, countAsCompaction: false,
                            migratedLegacyBaseSha256: migratedLegacyBaseSha,
                            migratedLegacyWalSha256: migratedLegacyWalSha,
                            strictUntrackedExistingProtection: strictUntrackedProtection,
                            initializationPending: true,
                            requireWalHashChain: true);
                        requireWalHashChain = true;
                        parsedSchemaVersion = DownloadOwnershipBaseDocument.CurrentSchemaVersion;
                        MigrationStepHookForTest?.Invoke("recovery_wal_after_strict_base");

                        WriteGenSidecarStrictUnlocked(baseGen, baseSeq, baseSeq, hasWal: false);
                        MigrationStepHookForTest?.Invoke("recovery_wal_after_gen");

                        staleAfterCrash = !TryDeleteStaleWalFile(wal);
                        MigrationStepHookForTest?.Invoke("recovery_wal_after_wal_delete");

                        if (!staleAfterCrash)
                        {
                            WriteCurrentSchemaBaseFileStrictUnlocked(
                                baseGen, baseSeq, rawEntries, countAsCompaction: false,
                                strictUntrackedExistingProtection: strictUntrackedProtection,
                                initializationPending: false,
                                requireWalHashChain: true);
                            initializationPending = false;
                            needsSchemaUpgradeSave = false;
                            migratedLegacyBaseSha = "";
                            migratedLegacyWalSha = "";
                        }
                        recoveredFromInitCrash = true;
                        baseStat = StatFileStrict(p);
                        walStat = StatFileStrict(wal);
                        genStat = StatFileStrict(genPath);
                        sidecar = ReadGenSidecarStrictUnlocked();
                    }
                }
                else if (!walStat.Exists &&
                         string.IsNullOrEmpty(migratedLegacyWalSha) &&
                         !string.IsNullOrEmpty(migratedLegacyBaseSha) &&
                         VerifyBaseOnlyLegacyMigrationCrashMatch(p, migratedLegacyBaseSha, rawEntries))
                {
                    // P1-01: 旧WALなし復旧でも、サイドカー保存より「先に」厳格保護有効＋InitializationPending=true の SchemaVersion=3 を永続化
                    if (parsedSchemaVersion == 2)
                    {
                        strictUntrackedProtection = true;
                    }
                    WriteCurrentSchemaBaseFileStrictUnlocked(
                        baseGen, baseSeq, rawEntries, countAsCompaction: false,
                        migratedLegacyBaseSha256: migratedLegacyBaseSha,
                        strictUntrackedExistingProtection: strictUntrackedProtection,
                        initializationPending: true,
                        requireWalHashChain: true);
                    requireWalHashChain = true;
                    parsedSchemaVersion = DownloadOwnershipBaseDocument.CurrentSchemaVersion;
                    MigrationStepHookForTest?.Invoke("recovery_baseonly_after_strict_base");

                    WriteGenSidecarStrictUnlocked(baseGen, baseSeq, baseSeq, hasWal: false);
                    MigrationStepHookForTest?.Invoke("recovery_baseonly_after_gen");

                    WriteCurrentSchemaBaseFileStrictUnlocked(
                        baseGen, baseSeq, rawEntries, countAsCompaction: false,
                        strictUntrackedExistingProtection: strictUntrackedProtection,
                        initializationPending: false,
                        requireWalHashChain: true);
                    initializationPending = false;
                    needsSchemaUpgradeSave = false;
                    migratedLegacyBaseSha = "";
                    migratedLegacyWalSha = "";
                    recoveredFromInitCrash = true;
                    baseStat = StatFileStrict(p);
                    genStat = StatFileStrict(genPath);
                    sidecar = ReadGenSidecarStrictUnlocked();
                }
                else if (baseGen == 1 && baseSeq == 0 && rawEntries.Count == 0 && !walStat.Exists)
                {
                    WriteGenSidecarStrictUnlocked(1, 0, 0, hasWal: false);
                    WriteCurrentSchemaBaseFileStrictUnlocked(
                        1, 0, rawEntries, countAsCompaction: false,
                        strictUntrackedExistingProtection: strictUntrackedProtection,
                        initializationPending: false);
                    initializationPending = false;
                    needsSchemaUpgradeSave = false;
                    recoveredFromInitCrash = true;
                    baseStat = StatFileStrict(p);
                    genStat = StatFileStrict(genPath);
                    sidecar = ReadGenSidecarStrictUnlocked();
                }
            }

            if (!recoveredFromInitCrash)
            {
                InvalidateInMemoryCache();
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"ダウンロード所有権の世代サイドカー({genPath})が消失しています（ベースJSON 第{baseGen}世代・{rawEntries.Count}件・初期化完了済み）。所有権の巻き戻りを防ぐため安全停止しました。");
            }

            if (staleAfterCrash)
            {
                var crashIdx = DownloadOwnershipIndex.BuildFrom(rawEntries, strictUntrackedProtection);
                _cachedMapPath = p;
                _cachedBaseExists = baseStat.Exists;
                _cachedBaseLength = baseStat.Length;
                _cachedBaseWriteTicks = baseStat.WriteTicks;
                _cachedWalExists = walStat.Exists;
                _cachedWalLength = walStat.Length;
                _cachedWalWriteTicks = walStat.WriteTicks;
                _cachedGenExists = genStat.Exists;
                _cachedGenLength = genStat.Length;
                _cachedGenWriteTicks = genStat.WriteTicks;
                _cachedWalLineCount = 0;
                _cachedGeneration = baseGen;
                _cachedBaseSeq = baseSeq;
                _cachedCurrentSeq = baseSeq;
                _cachedHasWalMarker = false;
                _cachedStaleWalBlocksAppend = true;
                _cachedStrictUntrackedProtection = strictUntrackedProtection;
                _cachedInitializationPending = initializationPending;
                _cachedWalChainHash = ComputeWalGenesisHash(baseGen, baseSeq);
                _cachedWalChainedMode = requireWalHashChain;
                _cachedRequireWalHashChain = requireWalHashChain;
                ResetCachedWalPrefixHasher(null);
                _cachedIndex = crashIdx;
                return crashIdx;
            }
        }

        if (sidecar.Exists)
        {
            if (baseGen < sidecar.Generation)
            {
                InvalidateInMemoryCache();
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"ダウンロード所有権マップの世代巻き戻りを検知しました (ベース第{baseGen}世代 < サイドカー第{sidecar.Generation}世代)。");
            }
            if (baseGen == sidecar.Generation && baseSeq != sidecar.BaseSeq)
            {
                InvalidateInMemoryCache();
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"ダウンロード所有権マップと世代サイドカーの BaseSeq が一致しません (ベース={baseSeq} / サイドカー={sidecar.BaseSeq})。");
            }
            if (baseGen > sidecar.Generation && !(baseGen == sidecar.Generation + 1 && baseSeq >= sidecar.LatestSeq))
            {
                InvalidateInMemoryCache();
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"ダウンロード所有権マップと世代サイドカーの世代遷移が不正です (ベース第{baseGen}世代 BaseSeq={baseSeq} / サイドカー第{sidecar.Generation}世代 LatestSeq={sidecar.LatestSeq})。");
            }
        }

        if (sidecar.Exists && sidecar.Generation == baseGen &&
            (sidecar.HasWal || sidecar.LatestSeq > baseSeq) &&
            (!walStat.Exists || walStat.Length == 0))
        {
            InvalidateInMemoryCache();
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"ダウンロード所有権WAL({wal})が欠落または0バイトのため、最新所有権を復元できず安全停止しました（世代={baseGen}, 期待Seq={sidecar.LatestSeq}）。");
        }

        var index = DownloadOwnershipIndex.BuildFrom(rawEntries, strictUntrackedProtection);
        long currentSeq = baseSeq;
        int walLines = 0;
        bool staleWalBlocksAppend = false;
        string currentWalChainHash = ComputeWalGenesisHash(baseGen, baseSeq);
        // P2-06: RequireWalHashChain=true の世代では先頭レコードからハッシュ連鎖(PrevH/H)を必須とする
        bool currentWalChainedMode = requireWalHashChain;
        bool sawAnyUnchainedWalRecord = false;
        byte[]? loadedCurrentGenWalBytes = null;

        if (walStat.Exists && walStat.Length > 0)
        {
            try
            {
                byte[] walBytes = File.ReadAllBytes(wal);
                // P1-01: サイドカーが現世代の WAL (LatestSeq > baseSeq または HasWal=true) を要求している場合、
                // 前世代 WAL を「コンパクション済み清掃対象」として誤認・削除・LatestSeq 巻き戻しすることを絶対禁止する
                bool sidecarRequiresCurrentGenWal =
                    sidecar.Exists &&
                    sidecar.Generation == baseGen &&
                    (sidecar.LatestSeq > baseSeq || sidecar.HasWal);

                // SchemaVersion=2(v0.7.18/v0.7.19) で .gen 保存直後・旧WAL削除前に中断した場合も、
                // サイドカーが現世代WALを要求していない(LatestSeq==baseSeq && !HasWal)かつ SHA-256 完全一致なら安全清掃して SchemaVersion=3 へ確定する
                bool allowMigratedLegacyWalCleanup =
                    (parsedSchemaVersion == DownloadOwnershipBaseDocument.CurrentSchemaVersion && initializationPending) ||
                    (parsedSchemaVersion == 2 && !string.IsNullOrEmpty(migratedLegacyWalSha));

                bool matchesMigratedLegacyWal =
                    isStructuredBase &&
                    allowMigratedLegacyWalCleanup &&
                    !sidecarRequiresCurrentGenWal &&
                    !string.IsNullOrEmpty(migratedLegacyWalSha) &&
                    string.Equals(ComputeBytesSha256(walBytes), migratedLegacyWalSha, StringComparison.OrdinalIgnoreCase);

                bool isCompactedOldWal =
                    isStructuredBase &&
                    !sidecarRequiresCurrentGenWal &&
                    IsAlreadyCompactedPreviousGenerationWal(walBytes, baseGen, baseSeq);

                if (matchesMigratedLegacyWal || isCompactedOldWal)
                {
                    // P1-01: サイドカーが旧世代のままだった場合のみ新世代へ進める（現世代 LatestSeq は絶対に巻き戻さない）
                    if (!sidecar.Exists || sidecar.Generation < baseGen)
                    {
                        WriteGenSidecarStrictUnlocked(baseGen, baseSeq, baseSeq, hasWal: false);
                        genStat = StatFileStrict(genPath);
                        sidecar = ReadGenSidecarStrictUnlocked();
                    }
                    if (matchesMigratedLegacyWal && (parsedSchemaVersion == 2 || !requireWalHashChain))
                    {
                        // P1-02: サイドカー保存済みであっても、SchemaVersion=2 の旧移行中断データ（旧WAL残存）は
                        // 所有権データの完全性を確認できないため、旧WAL削除前に厳格保護を有効化して SchemaVersion=3 を永続確保する
                        if (parsedSchemaVersion == 2)
                        {
                            strictUntrackedProtection = true;
                            index.StrictUntrackedExistingProtection = true;
                        }
                        WriteCurrentSchemaBaseFileStrictUnlocked(
                            baseGen, baseSeq, rawEntries, countAsCompaction: false,
                            migratedLegacyBaseSha256: migratedLegacyBaseSha,
                            migratedLegacyWalSha256: migratedLegacyWalSha,
                            strictUntrackedExistingProtection: strictUntrackedProtection,
                            initializationPending: true,
                            requireWalHashChain: true);
                        requireWalHashChain = true;
                        parsedSchemaVersion = DownloadOwnershipBaseDocument.CurrentSchemaVersion;
                        initializationPending = true;
                        baseStat = StatFileStrict(p);
                    }
                    if (!TryDeleteStaleWalFile(wal))
                    {
                        staleWalBlocksAppend = true;
                    }
                    else if (initializationPending || needsSchemaUpgradeSave)
                    {
                        WriteCurrentSchemaBaseFileStrictUnlocked(
                            baseGen, baseSeq, rawEntries, countAsCompaction: false,
                            strictUntrackedExistingProtection: strictUntrackedProtection,
                            initializationPending: false,
                            requireWalHashChain: true);
                        requireWalHashChain = true;
                        initializationPending = false;
                        needsSchemaUpgradeSave = false;
                        baseStat = StatFileStrict(p);
                    }
                    walStat = StatFileStrict(wal);
                }
                else
                {
                    ApplyWalBytesStrict(index, walBytes, wal, baseGen, ref currentSeq, ref walLines, ref currentWalChainHash, ref currentWalChainedMode, ref sawAnyUnchainedWalRecord);
                    loadedCurrentGenWalBytes = walBytes;
                }
            }
            catch (NonRetryableTransferException)
            {
                throw;
            }
            catch (Exception ex)
            {
                InvalidateInMemoryCache();
                string corruptWal = $"{wal}.corrupt.{DateTime.Now:yyyyMMddHHmmss}";
                try { File.Copy(wal, corruptWal, overwrite: true); } catch { }
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"ダウンロード所有権WAL({wal})が破損・途中切断または別世代のため安全停止しました。\n退避先: {corruptWal}\n原因: {ex.Message}",
                    ex);
            }
        }

        if (sidecar.Exists && sidecar.Generation == baseGen && currentSeq < sidecar.LatestSeq)
        {
            InvalidateInMemoryCache();
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"ダウンロード所有権WAL({wal})の末尾レコード欠落または巻き戻りを検知しました (WAL最新Seq={currentSeq} < サイドカー記録Seq={sidecar.LatestSeq})。");
        }

        // P2-03: 移行途中のまま .gen まで完了していたケース（旧WALなし等）を確定化
        if (isStructuredBase && initializationPending && !staleWalBlocksAppend)
        {
            WriteCurrentSchemaBaseFileStrictUnlocked(
                baseGen, baseSeq, rawEntries, countAsCompaction: false,
                strictUntrackedExistingProtection: strictUntrackedProtection,
                initializationPending: false);
            initializationPending = false;
            needsSchemaUpgradeSave = false;
            baseStat = StatFileStrict(p);
        }

        // P1-04 / P2-04: 未正規化の旧NASキーが含まれている場合の再正規化。
        // 旧WALが残存して削除できない(staleWalBlocksAppend==true)間は、世代番号を絶対に進めず
        // メモリ上の保護インデックスのみ正規化してディスク上の世代整合を維持する。
        if (isStructuredBase && index.Entries.Count > 0)
        {
            var canonicalized = CanonicalizeEntriesSafely(index.Entries, out bool anyKeyCanonicalized);
            if (anyKeyCanonicalized)
            {
                if (staleWalBlocksAppend)
                {
                    // P2-04: 旧WAL残存中は世代変更を保留し、読取時の所有権保護だけメモリ上で維持する
                    index = DownloadOwnershipIndex.BuildFrom(canonicalized, strictUntrackedProtection);
                }
                else
                {
                    long nextGen = baseGen + 1;
                    long nextBaseSeq = currentSeq;
                    WriteCurrentSchemaBaseFileStrictUnlocked(
                        nextGen, nextBaseSeq, canonicalized, countAsCompaction: false,
                        strictUntrackedExistingProtection: strictUntrackedProtection,
                        initializationPending: false);
                    WriteGenSidecarStrictUnlocked(nextGen, nextBaseSeq, nextBaseSeq, hasWal: false);
                    if (walStat.Exists && !TryDeleteStaleWalFile(wal))
                    {
                        staleWalBlocksAppend = true;
                    }
                    index = DownloadOwnershipIndex.BuildFrom(canonicalized, strictUntrackedProtection);
                    baseGen = nextGen;
                    baseSeq = nextBaseSeq;
                    walLines = 0;
                    currentWalChainHash = ComputeWalGenesisHash(baseGen, baseSeq);
                    requireWalHashChain = true;
                    currentWalChainedMode = true;
                    loadedCurrentGenWalBytes = null;
                    needsSchemaUpgradeSave = false;
                    baseStat = StatFileStrict(p);
                    walStat = StatFileStrict(wal);
                    genStat = StatFileStrict(genPath);
                    sidecar = ReadGenSidecarStrictUnlocked();
                }
            }
        }

        // P1-01: 旧形式と新形式が混在する WAL（または全件旧形式 WAL）が残っている場合は、
        // 同一世代のまま RequireWalHashChain=true だけを書き換えると次回起動時に Seq 1 を拒否してしまう。
        // そのため旧形式レコードを含む WAL が存在する場合は次世代へ安全にコンパクションしてから RequireWalHashChain=true を有効化する。
        if (isStructuredBase && !requireWalHashChain && !staleWalBlocksAppend && walStat.Exists && walLines > 0 && sawAnyUnchainedWalRecord)
        {
            long nextGen = baseGen + 1;
            long nextBaseSeq = currentSeq;
            WriteCurrentSchemaBaseFileStrictUnlocked(
                nextGen, nextBaseSeq, index.Entries, countAsCompaction: false,
                strictUntrackedExistingProtection: strictUntrackedProtection,
                initializationPending: false,
                requireWalHashChain: true);
            WriteGenSidecarStrictUnlocked(nextGen, nextBaseSeq, nextBaseSeq, hasWal: false);
            if (!TryDeleteStaleWalFile(wal))
            {
                staleWalBlocksAppend = true;
            }
            baseGen = nextGen;
            baseSeq = nextBaseSeq;
            walLines = 0;
            currentWalChainHash = ComputeWalGenesisHash(baseGen, baseSeq);
            requireWalHashChain = true;
            currentWalChainedMode = true;
            sawAnyUnchainedWalRecord = false;
            loadedCurrentGenWalBytes = null;
            needsSchemaUpgradeSave = false;
            baseStat = StatFileStrict(p);
            walStat = StatFileStrict(wal);
            genStat = StatFileStrict(genPath);
            sidecar = ReadGenSidecarStrictUnlocked();
        }
        else
        {
            bool allWalRecordsChained = !walStat.Exists || walLines == 0 || (!sawAnyUnchainedWalRecord && currentWalChainedMode);
            bool shouldUpgradeRequireWalChain = isStructuredBase && !requireWalHashChain && !staleWalBlocksAppend && allWalRecordsChained;
            if ((needsSchemaUpgradeSave || shouldUpgradeRequireWalChain) && !staleWalBlocksAppend)
            {
                bool enableWalChain = allWalRecordsChained;
                WriteCurrentSchemaBaseFileStrictUnlocked(
                    baseGen, baseSeq, rawEntries, countAsCompaction: false,
                    strictUntrackedExistingProtection: strictUntrackedProtection,
                    initializationPending: false,
                    requireWalHashChain: enableWalChain);
                requireWalHashChain = enableWalChain;
                if (enableWalChain) currentWalChainedMode = true;
                baseStat = StatFileStrict(p);
            }
        }

        if (sidecar.Exists &&
            (sidecar.IsLegacy3Field || (sidecar.Generation == baseGen && currentSeq > sidecar.LatestSeq)))
        {
            WriteGenSidecarStrictUnlocked(baseGen, baseSeq, currentSeq, hasWal: walLines > 0);
            genStat = StatFileStrict(genPath);
        }

        _cachedMapPath = p;
        _cachedBaseExists = baseStat.Exists;
        _cachedBaseLength = baseStat.Length;
        _cachedBaseWriteTicks = baseStat.WriteTicks;
        _cachedWalExists = walStat.Exists;
        _cachedWalLength = walStat.Length;
        _cachedWalWriteTicks = walStat.WriteTicks;
        _cachedGenExists = genStat.Exists;
        _cachedGenLength = genStat.Length;
        _cachedGenWriteTicks = genStat.WriteTicks;
        _cachedWalLineCount = walLines;
        _cachedGeneration = baseGen;
        _cachedBaseSeq = baseSeq;
        _cachedCurrentSeq = currentSeq;
        _cachedHasWalMarker = walLines > 0 || (sidecar.Exists && sidecar.Generation == baseGen && sidecar.HasWal);
        _cachedStaleWalBlocksAppend = staleWalBlocksAppend;
        _cachedStrictUntrackedProtection = strictUntrackedProtection;
        _cachedInitializationPending = initializationPending;
        _cachedWalChainHash = currentWalChainHash;
        _cachedWalChainedMode = currentWalChainedMode || requireWalHashChain;
        _cachedRequireWalHashChain = requireWalHashChain;
        ResetCachedWalPrefixHasher(loadedCurrentGenWalBytes);
        _cachedIndex = index;

        return index;
    }

    /// <summary>
    /// P1-02 / P2-04: キャッシュ維持中の NAS オンライン復帰を検知し再正規化する。
    /// 旧WALが残存して削除できない場合は世代変更を絶対に行わず（読取時はメモリ保護のみ、書込時は例外停止）
    /// ロック解除後に安全に世代更新を再開できるようにする。
    /// </summary>
    private static DownloadOwnershipIndex RecanonicalizeCachedIndexIfNeededUnlocked(DownloadOwnershipIndex index, bool requirePersistenceForMutation)
    {
        if (!index.HasRecanonicalizableKeys || !index.AnyKeyNeedsRecanonicalization())
        {
            return index;
        }

        var canonicalized = CanonicalizeEntriesSafely(index.Entries, out bool anyChanged);
        if (!anyChanged)
        {
            return index;
        }

        // P2-04: 世代変更前に旧WALの残存を共通ガードで必ず確認・清掃する
        if (!TryClearStaleWalBeforeGenerationMutationUnlocked())
        {
            if (requirePersistenceForMutation)
            {
                EnsureNoStaleWalBlocksGenerationMutationUnlocked("NAS再正規化による世代更新");
            }
            // 読取専用時はディスク上の世代を進めず、メモリ上の保護インデックスのみ返す
            return DownloadOwnershipIndex.BuildFrom(canonicalized, _cachedStrictUntrackedProtection);
        }

        string p = MapFilePath;
        string wal = WalFilePath;
        string genPath = GenFilePath;

        long nextGen = _cachedGeneration + 1;
        long nextBaseSeq = _cachedCurrentSeq;

        WriteCurrentSchemaBaseFileStrictUnlocked(
            nextGen,
            nextBaseSeq,
            canonicalized,
            countAsCompaction: false,
            strictUntrackedExistingProtection: _cachedStrictUntrackedProtection,
            initializationPending: false);
        WriteGenSidecarStrictUnlocked(nextGen, nextBaseSeq, nextBaseSeq, hasWal: false);
        bool oldWalDeleted = TryDeleteStaleWalFile(wal);

        var baseStat = StatFileStrict(p);
        var walStat = StatFileStrict(wal);
        var genStat = StatFileStrict(genPath);

        var updatedIndex = DownloadOwnershipIndex.BuildFrom(canonicalized, _cachedStrictUntrackedProtection);
        _cachedMapPath = p;
        _cachedBaseExists = baseStat.Exists;
        _cachedBaseLength = baseStat.Length;
        _cachedBaseWriteTicks = baseStat.WriteTicks;
        _cachedWalExists = walStat.Exists;
        _cachedWalLength = walStat.Length;
        _cachedWalWriteTicks = walStat.WriteTicks;
        _cachedGenExists = genStat.Exists;
        _cachedGenLength = genStat.Length;
        _cachedGenWriteTicks = genStat.WriteTicks;
        _cachedGeneration = nextGen;
        _cachedBaseSeq = nextBaseSeq;
        _cachedCurrentSeq = nextBaseSeq;
        _cachedHasWalMarker = false;
        _cachedWalLineCount = 0;
        _cachedStaleWalBlocksAppend = !oldWalDeleted;
        _cachedInitializationPending = false;
        _cachedWalChainHash = ComputeWalGenesisHash(nextGen, nextBaseSeq);
        _cachedWalChainedMode = true;
        _cachedRequireWalHashChain = true;
        ResetCachedWalPrefixHasher(null);
        _cachedIndex = updatedIndex;

        return updatedIndex;
    }

    private static DownloadOwnershipIndex EnsureSyncedIndexUnlocked(bool forMutation = false)
    {
        string p = MapFilePath;
        string wal = WalFilePath;
        string genPath = GenFilePath;
        var baseStat = StatFileStrict(p);
        var walStat = StatFileStrict(wal);
        var genStat = StatFileStrict(genPath);

        if (baseStat.Exists && !genStat.Exists)
        {
            InvalidateInMemoryCache();
            return LoadBaseAndWalFullUnlocked();
        }

        bool sameBase = _cachedIndex != null &&
                        string.Equals(_cachedMapPath, p, StringComparison.OrdinalIgnoreCase) &&
                        _cachedBaseExists == baseStat.Exists &&
                        _cachedBaseLength == baseStat.Length &&
                        _cachedBaseWriteTicks == baseStat.WriteTicks;

        if (sameBase)
        {
            bool sameGen = _cachedGenExists == genStat.Exists &&
                           _cachedGenLength == genStat.Length &&
                           _cachedGenWriteTicks == genStat.WriteTicks;
            bool sameWal = _cachedWalExists == walStat.Exists &&
                           _cachedWalLength == walStat.Length &&
                           _cachedWalWriteTicks == walStat.WriteTicks;

            // P2-04: 旧WALが排他ロックで削除できず残存している場合でも、
            // ベース・サイドカー・旧WALのすべてが無変更なら確認済みの現世代キャッシュを安全に読み取り利用可能にする。
            // 書込／世代更新(forMutation=true)は旧WAL削除完了まで引き続き禁止する。
            if (_cachedStaleWalBlocksAppend)
            {
                if (sameGen && sameWal)
                {
                    if (TryClearStaleWalBeforeGenerationMutationUnlocked())
                    {
                        return RecanonicalizeCachedIndexIfNeededUnlocked(_cachedIndex!, forMutation);
                    }
                    if (forMutation)
                    {
                        EnsureNoStaleWalBlocksGenerationMutationUnlocked("所有権データ更新");
                    }
                    return RecanonicalizeCachedIndexIfNeededUnlocked(_cachedIndex!, requirePersistenceForMutation: false);
                }
            }
            else if (sameGen && sameWal)
            {
                return RecanonicalizeCachedIndexIfNeededUnlocked(_cachedIndex!, forMutation);
            }
            else
            {
                var sidecar = sameGen
                    ? new GenSidecarInfo(_cachedGenExists, _cachedGeneration, _cachedBaseSeq, _cachedCurrentSeq, _cachedHasWalMarker, false)
                    : ReadGenSidecarStrictUnlocked();

                if (sidecar.Exists && !sidecar.IsLegacy3Field &&
                    sidecar.Generation == _cachedGeneration &&
                    sidecar.BaseSeq == _cachedBaseSeq)
                {
                    if (walStat.Exists && walStat.Length > _cachedWalLength)
                    {
                        try
                        {
                            long offset = _cachedWalExists ? _cachedWalLength : 0;
                            int deltaBytesLen = checked((int)(walStat.Length - offset));
                            byte[] buf = new byte[deltaBytesLen];
                            using (var fs = new FileStream(wal, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                            {
                                // P2-06: 増分同期前に既読範囲 [0 .. offset) の SHA-256 を検証し、
                                // 既存レコード部分の改ざん・バックアップ置換を確実に検知して安全停止する
                                if (offset > 0 && !VerifyStreamPrefixMatchesCachedHash(fs, offset))
                                {
                                    throw new InvalidDataException($"Previously read WAL prefix [0..{offset}) was altered or replaced in '{wal}'.");
                                }

                                fs.Seek(offset, SeekOrigin.Begin);
                                int totalRead = 0;
                                while (totalRead < deltaBytesLen)
                                {
                                    int r = fs.Read(buf, totalRead, deltaBytesLen - totalRead);
                                    if (r == 0) break;
                                    totalRead += r;
                                }
                                if (totalRead != deltaBytesLen)
                                {
                                    throw new IOException("Short read while syncing WAL delta.");
                                }
                                if (string.IsNullOrEmpty(_cachedWalChainHash))
                                {
                                    _cachedWalChainHash = ComputeWalGenesisHash(_cachedGeneration, _cachedBaseSeq);
                                }
                                if (_cachedRequireWalHashChain) _cachedWalChainedMode = true;
                                bool deltaUnchained = false;
                                ApplyWalBytesStrict(_cachedIndex!, buf, wal, _cachedGeneration, ref _cachedCurrentSeq, ref _cachedWalLineCount, ref _cachedWalChainHash, ref _cachedWalChainedMode, ref deltaUnchained);
                                _cachedWalPrefixHasher ??= IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                                _cachedWalPrefixHasher.AppendData(buf);
                            }

                            if (_cachedCurrentSeq < sidecar.LatestSeq)
                            {
                                throw new InvalidDataException($"WAL latest sequence ({_cachedCurrentSeq}) lags behind sidecar ({sidecar.LatestSeq}).");
                            }

                            _cachedWalExists = true;
                            _cachedWalLength = walStat.Length;
                            _cachedWalWriteTicks = walStat.WriteTicks;
                            _cachedGenExists = genStat.Exists;
                            _cachedGenLength = genStat.Length;
                            _cachedGenWriteTicks = genStat.WriteTicks;
                            _cachedHasWalMarker = sidecar.HasWal;
                            return RecanonicalizeCachedIndexIfNeededUnlocked(_cachedIndex!, forMutation);
                        }
                        catch (NonRetryableTransferException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            InvalidateInMemoryCache();
                            string corruptWal = $"{wal}.corrupt.{DateTime.Now:yyyyMMddHHmmss}";
                            try { File.Copy(wal, corruptWal, overwrite: true); } catch { }
                            throw new NonRetryableTransferException(
                                SafeUploadOutcome.RecoveryRequired,
                                $"ダウンロード所有権WAL({wal})の増分同期に失敗したため安全停止しました。\n退避先: {corruptWal}\n原因: {ex.Message}",
                                ex);
                        }
                    }
                }
            }
        }

        var loaded = LoadBaseAndWalFullUnlocked();
        if (forMutation && _cachedStaleWalBlocksAppend)
        {
            EnsureNoStaleWalBlocksGenerationMutationUnlocked("所有権データ更新");
        }
        return loaded;
    }

    /// <summary>
    /// P2-03: 初回作成時も InitializationPending=true -> .gen 作成 -> InitializationPending=false の順で確定し、
    /// 通常運用開始後に WAL・サイドカーが同時消失した場合に初期化状態と誤認しないようにする。
    /// </summary>
    private static void EnsureCurrentSchemaBaseInitializedBeforeWriteUnlocked(DownloadOwnershipIndex index)
    {
        string p = MapFilePath;
        string genPath = GenFilePath;
        if (_cachedBaseExists && _cachedGenExists && File.Exists(p) && File.Exists(genPath))
        {
            return;
        }

        WriteCurrentSchemaBaseFileStrictUnlocked(
            _cachedGeneration,
            _cachedBaseSeq,
            index.Entries,
            countAsCompaction: false,
            strictUntrackedExistingProtection: _cachedStrictUntrackedProtection,
            initializationPending: true);
        WriteGenSidecarStrictUnlocked(_cachedGeneration, _cachedBaseSeq, _cachedCurrentSeq, hasWal: _cachedWalLineCount > 0);
        WriteCurrentSchemaBaseFileStrictUnlocked(
            _cachedGeneration,
            _cachedBaseSeq,
            index.Entries,
            countAsCompaction: false,
            strictUntrackedExistingProtection: _cachedStrictUntrackedProtection,
            initializationPending: false);
        var baseStat = StatFileStrict(p);
        _cachedMapPath = p;
        _cachedBaseExists = baseStat.Exists;
        _cachedBaseLength = baseStat.Length;
        _cachedBaseWriteTicks = baseStat.WriteTicks;
        _cachedInitializationPending = false;
        _cachedRequireWalHashChain = true;
        _cachedWalChainedMode = true;
    }

    private static void AppendWalRecordStrictUnlocked(DownloadOwnershipIndex index, DownloadOwnershipWalRecord rec)
    {
        string wal = WalFilePath;
        string? dir = Path.GetDirectoryName(wal);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        // P2-04: 旧WAL残存時は共通ガードで追記を禁止
        EnsureNoStaleWalBlocksGenerationMutationUnlocked("WAL追記");

        EnsureCurrentSchemaBaseInitializedBeforeWriteUnlocked(index);

        rec.G = _cachedGeneration;
        rec.Seq = _cachedCurrentSeq + 1;
        if (string.IsNullOrEmpty(_cachedWalChainHash))
        {
            _cachedWalChainHash = ComputeWalGenesisHash(_cachedGeneration, _cachedBaseSeq);
        }
        rec.PrevH = _cachedWalChainHash;
        rec.H = ComputeWalRecordChainHash(rec.PrevH, rec);

        string line = JsonSerializer.Serialize(rec, JsonOpts) + "\n";
        byte[] bytes = new UTF8Encoding(false).GetBytes(line);

        try
        {
            using (var fs = new FileStream(wal, FileMode.Append, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            Interlocked.Increment(ref _walAppendCount);
            _cachedWalChainHash = rec.H;
            _cachedWalChainedMode = true;
            _cachedWalPrefixHasher ??= IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            _cachedWalPrefixHasher.AppendData(bytes);

            if (rec.Op == "D")
            {
                index.RemoveEntry(rec.K);
            }
            else
            {
                index.SetEntry(rec.K, new DownloadOwnershipEntry
                {
                    SourceKey = rec.S,
                    Confirmed = rec.C,
                    PreviousSourceKey = rec.P ?? ""
                });
            }

            _cachedCurrentSeq = rec.Seq;
            var walStat = StatFileStrict(wal);
            _cachedWalExists = walStat.Exists;
            _cachedWalLength = walStat.Length;
            _cachedWalWriteTicks = walStat.WriteTicks;
            _cachedWalLineCount++;

            WriteGenSidecarStrictUnlocked(_cachedGeneration, _cachedBaseSeq, _cachedCurrentSeq, hasWal: true);
        }
        catch (NonRetryableTransferException)
        {
            throw;
        }
        catch (Exception ex)
        {
            InvalidateInMemoryCache();
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"ダウンロード所有権WAL({wal})の保存に失敗しました（既存ファイル保護のため操作を中止します）: {ex.Message}",
                ex);
        }
    }

    private static void CompactIfNeededUnlocked(DownloadOwnershipIndex index, bool force = false, bool throwIfWalDeleteFails = false)
    {
        int threshold = CompactThresholdOverride ?? DefaultCompactThresholdLines;
        if (!force && _cachedWalLineCount < threshold) return;

        // P2-04: 前世代の旧WALが残存したままさらに世代を進めることを共通ガードで禁止
        EnsureNoStaleWalBlocksGenerationMutationUnlocked("コンパクション");

        string p = MapFilePath;
        string wal = WalFilePath;
        long nextGen = _cachedGeneration + 1;
        long nextBaseSeq = _cachedCurrentSeq;

        WriteCurrentSchemaBaseFileStrictUnlocked(
            nextGen,
            nextBaseSeq,
            index.Entries,
            countAsCompaction: true,
            strictUntrackedExistingProtection: _cachedStrictUntrackedProtection,
            initializationPending: false);

        WriteGenSidecarStrictUnlocked(nextGen, nextBaseSeq, nextBaseSeq, hasWal: false);
        bool oldWalDeleted = TryDeleteStaleWalFile(wal);

        var baseStat = StatFileStrict(p);
        var walStat = StatFileStrict(wal);
        _cachedMapPath = p;
        _cachedBaseExists = baseStat.Exists;
        _cachedBaseLength = baseStat.Length;
        _cachedBaseWriteTicks = baseStat.WriteTicks;
        _cachedWalExists = walStat.Exists;
        _cachedWalLength = walStat.Length;
        _cachedWalWriteTicks = walStat.WriteTicks;
        _cachedGeneration = nextGen;
        _cachedBaseSeq = nextBaseSeq;
        _cachedCurrentSeq = nextBaseSeq;
        _cachedHasWalMarker = false;
        _cachedWalLineCount = 0;
        _cachedStaleWalBlocksAppend = !oldWalDeleted;
        _cachedInitializationPending = false;
        _cachedWalChainHash = ComputeWalGenesisHash(nextGen, nextBaseSeq);
        _cachedWalChainedMode = true;
        _cachedRequireWalHashChain = true;
        ResetCachedWalPrefixHasher(null);

        if (!oldWalDeleted && throwIfWalDeleteFails)
        {
            throw new IOException($"コンパクション完了後に旧世代WAL({wal})を削除できませんでした（新世代追記・世代更新は削除完了までブロックされます）。");
        }
    }

    public static void CompactNowStrict()
    {
        ExecuteWithLockStrict(() =>
        {
            var index = EnsureSyncedIndexUnlocked(forMutation: true);
            CompactIfNeededUnlocked(index, force: true, throwIfWalDeleteFails: true);
            return true;
        });
    }

    public static DownloadOwnershipIndex LoadSnapshotIndexStrict()
    {
        return ExecuteWithLockStrict(() => LoadBaseAndWalFullUnlocked().Clone());
    }

    public static Dictionary<string, DownloadOwnershipEntry> LoadSnapshotStrict()
    {
        return LoadSnapshotIndexStrict().Entries;
    }

    public static bool IsStrictUntrackedExistingProtectionActive()
    {
        return ExecuteWithLockStrict(() => EnsureSyncedIndexUnlocked(forMutation: false).StrictUntrackedExistingProtection);
    }

    public static (DownloadOwnershipEntry? Entry, bool StrictUntrackedExistingProtection) TryGetEntryWithPolicyStrict(string localPath)
    {
        if (string.IsNullOrWhiteSpace(localPath)) return (null, false);
        return ExecuteWithLockStrict(() =>
        {
            var index = EnsureSyncedIndexUnlocked(forMutation: false);
            DownloadOwnershipEntry? copy = index.Entries.TryGetValue(NormalizeLocalKey(localPath), out var entry)
                ? new DownloadOwnershipEntry
                {
                    SourceKey = entry.SourceKey,
                    Confirmed = entry.Confirmed,
                    PreviousSourceKey = entry.PreviousSourceKey
                }
                : null;
            return (copy, index.StrictUntrackedExistingProtection);
        });
    }

    public static DownloadOwnershipEntry? TryGetEntryStrict(string localPath)
        => TryGetEntryWithPolicyStrict(localPath).Entry;

    public static string? TryGetConfirmedOwnerStrict(string localPath)
    {
        var entry = TryGetEntryStrict(localPath);
        return entry is { Confirmed: true } ? entry.SourceKey : null;
    }

    public static void RecordOwner(string localPath, string sourceKey)
    {
        if (string.IsNullOrWhiteSpace(localPath) || string.IsNullOrWhiteSpace(sourceKey)) return;
        ExecuteWithLockStrict(() =>
        {
            var index = EnsureSyncedIndexUnlocked(forMutation: true);
            string normKey = NormalizeLocalKey(localPath);
            AppendWalRecordStrictUnlocked(index, new DownloadOwnershipWalRecord
            {
                Op = "S",
                K = normKey,
                S = sourceKey,
                C = true,
                P = ""
            });
            CompactIfNeededUnlocked(index);
            return true;
        });
    }

    public static string CommitDownloadedFileAtomically(
        string localBaseDir,
        string candidateLocalPath,
        string remoteFullPath,
        string resourceKey,
        bool wasTransformed,
        Action<string, bool> moveFileToFinalDest,
        bool candidateExistedBeforeDownload = true,
        IReadOnlySet<string>? preexistingLocalPathsAtStart = null)
    {
        ValidateNotProtectedFtpdxSafetyFilePath(candidateLocalPath);
        string expectedSourceKey = BuildSourceKey(resourceKey, remoteFullPath);
        return ExecuteWithLockStrict(() =>
        {
            var index = EnsureSyncedIndexUnlocked(forMutation: true);
            var detectedExternalConflicts = new List<string>();
            string resolved = FtpTransferEngine.ResolveDownloadLocalPathWithOwnershipMap(
                localBaseDir,
                candidateLocalPath,
                remoteFullPath,
                expectedSourceKey,
                wasTransformed,
                index,
                candidateExistedBeforeDownload,
                detectedExternalConflicts,
                preexistingLocalPathsAtStart);
            ValidateNotProtectedFtpdxSafetyFilePath(resolved);

            string normKey = NormalizeLocalKey(resolved);
            string normCandidate = NormalizeLocalKey(candidateLocalPath);

            bool hadPrevious = index.Entries.TryGetValue(normKey, out var previousEntry);
            var previousCopy = hadPrevious && previousEntry != null
                ? new DownloadOwnershipEntry
                {
                    SourceKey = previousEntry.SourceKey,
                    Confirmed = previousEntry.Confirmed,
                    PreviousSourceKey = previousEntry.PreviousSourceKey
                }
                : null;

            // P1-01 (v0.7.32): 元の保存先候補について初回不存在(candidateExistedBeforeDownload == false)が確定している場合、
            // 仮に preexistingLocalPathsAtStart と矛盾があっても安全側を優先し、元の保存先候補の外部ファイル保護を絶対に解除しない。
            bool IsTrustedPreexistingAtStart(string normalizedPath)
            {
                if (preexistingLocalPathsAtStart == null) return false;
                if (!candidateExistedBeforeDownload &&
                    string.Equals(normalizedPath, normCandidate, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                return preexistingLocalPathsAtStart.Contains(normalizedPath);
            }

            // P1-04 / P2-01: 未確定の所有権予約(Confirmed=false)は上書き許可に絶対に使用しない。
            // 一方、転送開始時点に既に実在していた正常な確定済み保存先（preexistingLocalPathsAtStart に記録済み）へ
            // 解決された場合は同一所有者として安全に再利用・上書き更新を許可し、不要な別名増殖や正常所有権の無効化を防ぐ。
            bool sameOwnerOverwrite = previousCopy is { Confirmed: true } &&
                                      IsExactTrustedOwnerMatch(previousCopy.SourceKey, expectedSourceKey);
            bool hasUnconfirmedReservation = previousCopy is { Confirmed: false };
            bool sameResolvedAsCandidate = string.Equals(normKey, normCandidate, StringComparison.OrdinalIgnoreCase);
            bool resolvedExistedBeforeDownload = sameResolvedAsCandidate
                ? candidateExistedBeforeDownload
                : IsTrustedPreexistingAtStart(normKey);

            bool allowOverwrite = resolvedExistedBeforeDownload &&
                                  !hasUnconfirmedReservation &&
                                  (sameOwnerOverwrite || (sameResolvedAsCandidate && !wasTransformed && !index.StrictUntrackedExistingProtection));

            // P1-02 / P2-01 / P1-01 (v0.7.32): 元の保存先候補および代替保存先の探索中に衝突したパス、
            // ならびに同一ディレクトリ内で転送開始時に不存在だったのに転送中に出現した過去の確定済み保存先についてのみ
            // ExternalFileOwnerSentinel (Confirmed=false) を WAL へ永続保存する。
            // 転送開始時に既に存在していた正常な確定済み保存先および他リモートファイルの正常な所有権は絶対に無効化しない。
            if (!candidateExistedBeforeDownload && !sameResolvedAsCandidate && detectedExternalConflicts.Count > 0)
            {
                string? resolvedDirRaw = Path.GetDirectoryName(resolved);
                if (!string.IsNullOrEmpty(resolvedDirRaw))
                {
                    string canonicalResolvedDir = NormalizeLocalKey(resolvedDirRaw);
                    var prevConfirmedForSameSource = index.GetConfirmedPathsForSource(expectedSourceKey);
                    if (prevConfirmedForSameSource != null)
                    {
                        foreach (string prevPath in prevConfirmedForSameSource.ToList())
                        {
                            if (string.Equals(prevPath, normKey, StringComparison.OrdinalIgnoreCase)) continue;
                            if (IsTrustedPreexistingAtStart(prevPath))
                            {
                                // 転送開始前から存在していた正常な確定済みファイルは保護対象（外部ファイル）にしない
                                continue;
                            }
                            string? prevParentRaw = Path.GetDirectoryName(prevPath);
                            if (string.IsNullOrEmpty(prevParentRaw)) continue;
                            if (!string.Equals(NormalizeLocalKey(prevParentRaw), canonicalResolvedDir, StringComparison.OrdinalIgnoreCase)) continue;
                            string projected = Path.Combine(resolvedDirRaw, Path.GetFileName(prevPath));
                            string normProjected = NormalizeLocalKey(projected);
                            if (IsTrustedPreexistingAtStart(normProjected))
                            {
                                continue;
                            }
                            if (File.Exists(projected) || File.Exists(prevPath))
                            {
                                detectedExternalConflicts.Add(prevPath);
                            }
                        }
                    }
                }
            }

            foreach (string conflictNormKey in detectedExternalConflicts.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (string.Equals(conflictNormKey, normKey, StringComparison.OrdinalIgnoreCase)) continue;
                if (IsTrustedPreexistingAtStart(conflictNormKey))
                {
                    // P2-01: 転送開始時点に既に実在していた正常な保存先は絶対に外部ファイル扱いへ降格しない
                    continue;
                }

                // 別のリモートファイルが保有する正常な所有権は絶対に無効化しない
                if (index.Entries.TryGetValue(conflictNormKey, out var existingEntry) &&
                    existingEntry != null &&
                    !string.Equals(existingEntry.SourceKey, ExternalFileOwnerSentinel, StringComparison.Ordinal) &&
                    !IsExactTrustedOwnerMatch(existingEntry.SourceKey, expectedSourceKey))
                {
                    continue;
                }

                bool needsProtect =
                    existingEntry == null ||
                    existingEntry.Confirmed ||
                    !string.Equals(existingEntry.SourceKey, ExternalFileOwnerSentinel, StringComparison.Ordinal);
                if (needsProtect)
                {
                    AppendWalRecordStrictUnlocked(index, new DownloadOwnershipWalRecord
                    {
                        Op = "S",
                        K = conflictNormKey,
                        S = ExternalFileOwnerSentinel,
                        C = false,
                        P = ""
                    });
                }
            }

            string prevSource = previousCopy != null
                ? (previousCopy.Confirmed ? previousCopy.SourceKey : previousCopy.PreviousSourceKey)
                : "";

            AppendWalRecordStrictUnlocked(index, new DownloadOwnershipWalRecord
            {
                Op = "S",
                K = normKey,
                S = expectedSourceKey,
                C = false,
                P = prevSource
            });

            try
            {
                moveFileToFinalDest(resolved, allowOverwrite);
            }
            catch (Exception moveEx)
            {
                bool externalRaceDetected = !allowOverwrite && moveEx is IOException && File.Exists(resolved);
                try
                {
                    if (externalRaceDetected)
                    {
                        // P1-02: File.Move 直前のレースで外部アプリがファイルを作成した場合も、
                        // 古い確定済み所有権へ戻さず外部保護状態(Confirmed=false)を永続保存する
                        AppendWalRecordStrictUnlocked(index, new DownloadOwnershipWalRecord
                        {
                            Op = "S",
                            K = normKey,
                            S = ExternalFileOwnerSentinel,
                            C = false,
                            P = ""
                        });
                    }
                    else if (previousCopy != null)
                    {
                        AppendWalRecordStrictUnlocked(index, new DownloadOwnershipWalRecord
                        {
                            Op = "S",
                            K = normKey,
                            S = previousCopy.SourceKey,
                            C = previousCopy.Confirmed,
                            P = previousCopy.PreviousSourceKey
                        });
                    }
                    else
                    {
                        AppendWalRecordStrictUnlocked(index, new DownloadOwnershipWalRecord
                        {
                            Op = "D",
                            K = normKey
                        });
                    }
                }
                catch { }

                if (externalRaceDetected)
                {
                    throw new NonRetryableTransferException(
                        SafeUploadOutcome.RecoveryRequired,
                        $"保存先ファイルが外部プロセスにより同時作成されたため上書きを防止して停止しました: {resolved}",
                        moveEx);
                }
                throw;
            }

            AppendWalRecordStrictUnlocked(index, new DownloadOwnershipWalRecord
            {
                Op = "S",
                K = normKey,
                S = expectedSourceKey,
                C = true,
                P = ""
            });
            CompactIfNeededUnlocked(index);
            return resolved;
        });
    }

    public static string CommitDownloadedFileAtomically(
        string localBaseDir,
        string candidateLocalPath,
        string remoteFullPath,
        string resourceKey,
        bool wasTransformed,
        Action<string> moveFileToFinalDest)
    {
        return CommitDownloadedFileAtomically(
            localBaseDir,
            candidateLocalPath,
            remoteFullPath,
            resourceKey,
            wasTransformed,
            (resolvedPath, _) => moveFileToFinalDest(resolvedPath),
            candidateExistedBeforeDownload: true);
    }
}

internal static class FtpSafeMutationExecutor
{
    public static async Task ExecuteDeleteOnceWithVerificationAsync(
        string remotePath,
        Func<CancellationToken, Task> deleteOnceAsync,
        Func<CancellationToken, Task> reconnectForVerifyAsync,
        Func<string, CancellationToken, Task<RemoteFileExistence>> checkExistsThreeStateAsync,
        Func<Exception, bool> isProtocolRejection,
        CancellationToken ct)
    {
        try
        {
            await deleteOnceAsync(ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (isProtocolRejection(ex))
        {
            throw;
        }
        catch (Exception netEx)
        {
            RemoteFileExistence stateAfter = RemoteFileExistence.Unknown;
            try
            {
                await reconnectForVerifyAsync(ct);
                stateAfter = await checkExistsThreeStateAsync(remotePath, ct);
            }
            catch { }

            string stateDesc = stateAfter switch
            {
                RemoteFileExistence.NotFound => "現在サーバー上に存在しません（切断直前に削除された可能性があります）",
                RemoteFileExistence.Exists => "現在サーバー上に同名項目が存在します（別処理による再作成の誤削除を防ぐため自動再実行を中止しました）",
                _ => "現在の存在状態を確認できませんでした"
            };

            throw new IOException(
                $"削除命令の実行中に通信異常が発生したため、安全のため削除を自動再実行しませんでした ({remotePath})。\n" +
                $"確認結果: {stateDesc}\n元のエラー: {netEx.Message}",
                netEx);
        }
    }

    public static async Task ExecuteRenameWithVerificationAsync(
        string oldRemotePath,
        string newRemotePath,
        Func<string, CancellationToken, Task<RemoteFileExistence>> checkExistsThreeStateAsync,
        Func<CancellationToken, Task> renameOnceAsync,
        Func<CancellationToken, Task> reconnectForVerifyAsync,
        Func<Exception, bool> isProtocolRejection,
        CancellationToken ct)
    {
        var destBefore = await checkExistsThreeStateAsync(newRemotePath, ct);
        if (destBefore is RemoteFileExistence.Exists or RemoteFileExistence.DirectoryConflict)
        {
            throw new IOException($"改名先に同名のファイルまたはフォルダが既に存在するため中止しました: {newRemotePath}");
        }
        if (destBefore == RemoteFileExistence.Unknown)
        {
            throw new IOException($"改名先の存在確認が確定できないため安全のため改名を中止しました: {newRemotePath}");
        }

        try
        {
            await renameOnceAsync(ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (isProtocolRejection(ex))
        {
            throw;
        }
        catch (Exception netEx)
        {
            RemoteFileExistence oldAfter = RemoteFileExistence.Unknown;
            RemoteFileExistence newAfter = RemoteFileExistence.Unknown;
            try
            {
                await reconnectForVerifyAsync(ct);
                oldAfter = await checkExistsThreeStateAsync(oldRemotePath, ct);
                newAfter = await checkExistsThreeStateAsync(newRemotePath, ct);
            }
            catch { }

            if (oldAfter == RemoteFileExistence.NotFound && newAfter == RemoteFileExistence.Exists)
            {
                return;
            }

            throw new IOException(
                $"改名命令の実行中に通信異常が発生したため、安全のため改名を自動再実行しませんでした ({oldRemotePath} -> {newRemotePath})。\n" +
                $"確認結果: 元={oldAfter} / 先={newAfter}\n元のエラー: {netEx.Message}",
                netEx);
        }
    }

    public static async Task<bool> ExecuteCreateDirectoryWithVerificationAsync(
        string remotePath,
        Func<CancellationToken, Task<bool>> createOnceAsync,
        Func<CancellationToken, Task> reconnectForVerifyAsync,
        Func<string, CancellationToken, Task<RemoteDirectoryExistence>> checkDirExistsStrictlyAsync,
        Func<Exception, bool> isProtocolRejection,
        CancellationToken ct)
    {
        try
        {
            bool created = await createOnceAsync(ct);
            if (!created)
            {
                // false 返却時も本当に既存フォルダなのか、同名通常ファイル衝突なのかを確認する
                var state = await checkDirExistsStrictlyAsync(remotePath, ct);
                if (state == RemoteDirectoryExistence.FileConflict)
                {
                    throw new IOException($"同名の通常ファイルが既に存在するためフォルダを作成できません: {remotePath}");
                }
                if (state != RemoteDirectoryExistence.DirectoryExists)
                {
                    throw new IOException($"フォルダを作成できませんでした（確認結果: {state}）: {remotePath}");
                }
            }
            return created;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (isProtocolRejection(ex))
        {
            throw;
        }
        catch (Exception netEx)
        {
            RemoteDirectoryExistence dirAfter = RemoteDirectoryExistence.Unknown;
            try
            {
                await reconnectForVerifyAsync(ct);
                dirAfter = await checkDirExistsStrictlyAsync(remotePath, ct);
            }
            catch { }

            if (dirAfter == RemoteDirectoryExistence.DirectoryExists)
            {
                return true;
            }
            if (dirAfter == RemoteDirectoryExistence.FileConflict)
            {
                throw new IOException(
                    $"同名の通常ファイルが存在するためフォルダを作成できませんでした: {remotePath} ({netEx.Message})",
                    netEx);
            }

            throw new IOException(
                $"フォルダ作成中に通信異常が発生しました（確認結果: {dirAfter}）: {remotePath} ({netEx.Message})",
                netEx);
        }
    }
}

public class FtpTransferEngine : IAsyncDisposable
{
    public const string DefaultRemoteArchiveTrashDir = "/.ftpdx_trash";

    /// <summary>
    /// v0.8.0: サーバー側旧ファイル自動保存（ごみ箱フォルダ）パスの厳密検証・正規化。
    /// ・空文字、制御文字、バックスラッシュ、"." / ".." セグメント、およびルート "/" 単体を禁止する。
    /// </summary>
    public static string ValidateAndNormalizeRemoteArchiveTrashDir(string? rawTrashDir)
    {
        if (string.IsNullOrWhiteSpace(rawTrashDir))
        {
            throw new ArgumentException("サーバー上の退避フォルダ（ごみ箱）パスを入力してください。", nameof(rawTrashDir));
        }

        string trimmed = rawTrashDir.Trim();
        if (trimmed.Contains('\r') || trimmed.Contains('\n') || trimmed.Contains('\0') || trimmed.Contains('\\') || trimmed.Any(char.IsControl))
        {
            throw new ArgumentException("サーバー上の退避フォルダパスに使用できない制御文字またはバックスラッシュが含まれています。", nameof(rawTrashDir));
        }

        string withLeadingSlash = trimmed.StartsWith("/", StringComparison.Ordinal) ? trimmed : "/" + trimmed;
        string[] rawSegs = withLeadingSlash.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (rawSegs.Length == 0)
        {
            throw new ArgumentException("ルートディレクトリ (/) 自体は退避フォルダ（ごみ箱）として指定できません。例: /.ftpdx_trash", nameof(rawTrashDir));
        }

        foreach (string seg in rawSegs)
        {
            if (seg is "." or "..")
            {
                throw new ArgumentException("サーバー上の退避フォルダパスに '.' または '..' は指定できません。", nameof(rawTrashDir));
            }
            if (seg.Length > 200)
            {
                throw new ArgumentException("サーバー上の退避フォルダ名が長すぎます。", nameof(rawTrashDir));
            }
        }

        return "/" + string.Join("/", rawSegs);
    }

    internal static bool IsRemotePathUnderDirectory(string remotePath, string remoteDir)
    {
        if (string.IsNullOrWhiteSpace(remotePath) || string.IsNullOrWhiteSpace(remoteDir)) return false;
        string normPath = UploadRecoveryJournal.CanonicalizeRemotePathForLockComparison(remotePath).TrimEnd('/');
        string normDir = UploadRecoveryJournal.CanonicalizeRemotePathForLockComparison(remoteDir).TrimEnd('/');
        if (string.IsNullOrEmpty(normDir)) return true;
        if (string.Equals(normPath, normDir, StringComparison.OrdinalIgnoreCase)) return true;
        return normPath.StartsWith(normDir + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// P2-02 (v0.8.2): FTP接続先(ResourceKey)・モード・退避先パス(大文字小文字区別)を組み合わせた
    /// 一意のセキュリティ確認スコープキーを生成する。
    /// </summary>
    public static string BuildRemoteArchiveAckScopeKey(
        string? resourceKey,
        RemoteOldFileArchiveMode mode,
        string? trashDir = null)
    {
        if (mode == RemoteOldFileArchiveMode.Off || string.IsNullOrWhiteSpace(resourceKey))
        {
            return "";
        }

        string rk = resourceKey.Trim();
        if (mode == RemoteOldFileArchiveMode.RenameInPlace)
        {
            return $"v1:rename:{rk.Length}:{rk}";
        }

        if (mode == RemoteOldFileArchiveMode.MoveToTrashDir)
        {
            string normTrash = ValidateAndNormalizeRemoteArchiveTrashDir(trashDir);
            return $"v1:trash:{rk.Length}:{rk}:{normTrash}";
        }

        return "";
    }

    /// <summary>
    /// P1-01 / P2-02 (v0.8.2): Web公開フォルダでの旧ファイル露出リスクに対するユーザー明示確認が必要かを
    /// FTP接続先(ResourceKey)・モード・退避先パス（大文字・小文字を区別）単位で判定する。
    /// 異なるFTPサーバー・ポート・アカウント、または大文字小文字が異なるごみ箱パスへは確認結果を引き継がない。
    /// </summary>
    public static bool RequiresRemoteArchiveSecurityConfirmation(
        string? resourceKey,
        RemoteOldFileArchiveMode mode,
        string? trashDir,
        IEnumerable<string>? acknowledgedScopes)
    {
        if (mode == RemoteOldFileArchiveMode.Off) return false;
        if (string.IsNullOrWhiteSpace(resourceKey)) return true;

        string scopeKey;
        try
        {
            scopeKey = BuildRemoteArchiveAckScopeKey(resourceKey, mode, trashDir);
        }
        catch
        {
            return true;
        }

        if (string.IsNullOrEmpty(scopeKey) || acknowledgedScopes == null)
        {
            return true;
        }

        return !acknowledgedScopes.Contains(scopeKey, StringComparer.Ordinal);
    }

    /// <summary>
    /// P2-03 (v0.8.1): 日時＋固有識別子(6桁Hex)のバッチタグを生成し、同秒開始の他バッチとの衝突を防止する。
    /// </summary>
    public static string BuildRemoteArchiveBatchTag()
        => $"{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}";

    /// <summary>
    /// P2-04 (v0.8.1): UTF-8 バイト数上限以内でサロゲートペア・マルチバイト文字を壊さず安全に切り詰める。
    /// </summary>
    internal static string TruncateUtf8Safe(string text, int maxUtf8Bytes)
    {
        if (string.IsNullOrEmpty(text) || maxUtf8Bytes <= 0) return "";
        if (Encoding.UTF8.GetByteCount(text) <= maxUtf8Bytes) return text;

        var sb = new StringBuilder(Math.Min(text.Length, maxUtf8Bytes));
        int usedBytes = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            int runeBytes = rune.Utf8SequenceLength;
            if (usedBytes + runeBytes > maxUtf8Bytes) break;
            sb.Append(rune.ToString());
            usedBytes += runeBytes;
        }
        return sb.ToString();
    }

    /// <summary>
    /// P2-04 (v0.8.1): Linux (255バイト制限) / Windows 双方で安全に退避リネームできるよう、
    /// UTF-8 バイト数を基準に切り詰め、切り詰めが発生した場合のみ元ファイル名のハッシュを付与して別名衝突を防ぐ。
    /// </summary>
    internal static string BuildBoundedBackupFileNameWithTrailingSuffix(string fileName, string trailingSuffix, int maxUtf8Bytes = 240)
    {
        string safeBase = string.IsNullOrEmpty(fileName) ? "file" : fileName;
        int baseBytes = Encoding.UTF8.GetByteCount(safeBase);
        int suffixBytes = Encoding.UTF8.GetByteCount(trailingSuffix);
        if (baseBytes + suffixBytes <= maxUtf8Bytes)
        {
            return $"{safeBase}{trailingSuffix}";
        }

        string truncHash = ComputeShortDeterministicHash(safeBase);
        string hashAndSuffix = $"_{truncHash}{trailingSuffix}";
        int reservedBytes = Encoding.UTF8.GetByteCount(hashAndSuffix);
        int maxBaseBytes = Math.Max(1, maxUtf8Bytes - reservedBytes);
        string truncated = TruncateUtf8Safe(safeBase, maxBaseBytes).TrimEnd(' ', '.');
        if (string.IsNullOrEmpty(truncated)) truncated = "_";
        return $"{truncated}{hashAndSuffix}";
    }

    /// <summary>
    /// P2-04 (v0.8.1): ごみ箱移動時の連番付与・長名ファイル名を UTF-8 バイト数基準で安全に制限し、
    /// 切り詰め発生時は元ファイル名ハッシュを付与して衝突を防ぐ。
    /// </summary>
    internal static string BuildBoundedRemoteArchiveFileNameWithSuffix(string baseFileName, string suffixTag, int maxUtf8Bytes = 240)
    {
        string safeBase = string.IsNullOrEmpty(baseFileName) ? "file" : baseFileName;
        string ext = Path.GetExtension(safeBase);
        string stem;
        if (!string.IsNullOrEmpty(ext) && Encoding.UTF8.GetByteCount(ext) <= 32 && safeBase.Length > ext.Length)
        {
            stem = safeBase[..^ext.Length];
        }
        else
        {
            ext = "";
            stem = safeBase;
        }

        string direct = $"{stem}{suffixTag}{ext}";
        if (Encoding.UTF8.GetByteCount(direct) <= maxUtf8Bytes)
        {
            return direct;
        }

        string truncHash = ComputeShortDeterministicHash(safeBase);
        string combinedSuffix = $"_{truncHash}{suffixTag}{ext}";
        int reservedBytes = Encoding.UTF8.GetByteCount(combinedSuffix);
        int maxStemBytes = Math.Max(1, maxUtf8Bytes - reservedBytes);
        string truncatedStem = TruncateUtf8Safe(stem, maxStemBytes).TrimEnd(' ', '.');
        if (string.IsNullOrEmpty(truncatedStem)) truncatedStem = "_";
        return $"{truncatedStem}{combinedSuffix}";
    }

    public static string BuildRemoteArchiveCandidatePath(
        string remotePath,
        RemoteOldFileArchiveConfig config,
        string timestampTag,
        int attempt = 1)
    {
        string exact = ValidateExactRemotePath(remotePath);
        int lastSlash = exact.LastIndexOf('/');
        string remoteDir = lastSlash > 0 ? exact[..lastSlash] : "/";
        string dirPrefix = remoteDir == "/" ? "" : remoteDir;
        string leaf = lastSlash >= 0 ? exact[(lastSlash + 1)..] : exact;
        if (string.IsNullOrWhiteSpace(leaf)) leaf = "file";

        string safeTs = string.IsNullOrWhiteSpace(timestampTag)
            ? BuildRemoteArchiveBatchTag()
            : timestampTag.Trim();

        if (config.Mode == RemoteOldFileArchiveMode.RenameInPlace)
        {
            string suffix = attempt <= 1 ? $".{safeTs}.bak" : $".{safeTs}_{attempt}.bak";
            string renamedLeaf = BuildBoundedBackupFileNameWithTrailingSuffix(leaf, suffix);
            return $"{dirPrefix}/{renamedLeaf}";
        }

        if (config.Mode == RemoteOldFileArchiveMode.MoveToTrashDir)
        {
            string normTrash = ValidateAndNormalizeRemoteArchiveTrashDir(config.TrashDirectory);
            if (IsRemotePathUnderDirectory(exact, normTrash) || IsRemotePathUnderDirectory(normTrash, exact))
            {
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"アップロード先 ({exact}) がサーバー退避フォルダ ({normTrash}) と重複または親子衝突するため、循環退避を防ぐ目的でアップロードを中止しました。");
            }

            string relParent = dirPrefix.TrimStart('/');
            string archiveLeaf = attempt <= 1
                ? BuildBoundedRemoteArchiveFileNameWithSuffix(leaf, "")
                : BuildBoundedRemoteArchiveFileNameWithSuffix(leaf, $"_{attempt}");
            return string.IsNullOrEmpty(relParent)
                ? $"{normTrash}/{safeTs}/{archiveLeaf}"
                : $"{normTrash}/{safeTs}/{relParent}/{archiveLeaf}";
        }

        throw new InvalidOperationException($"Unsupported RemoteOldFileArchiveMode: {config.Mode}");
    }

    internal static bool IsManagedInternalOldTempPath(string remotePath, string oldRemotePath)
    {
        if (string.IsNullOrWhiteSpace(remotePath) || string.IsNullOrWhiteSpace(oldRemotePath)) return false;
        if (string.Equals(remotePath, oldRemotePath, StringComparison.Ordinal)) return false;

        int oldSlash = oldRemotePath.LastIndexOf('/');
        int mainSlash = remotePath.LastIndexOf('/');
        string oldDir = oldSlash > 0 ? oldRemotePath[..oldSlash] : "/";
        string mainDir = mainSlash > 0 ? remotePath[..mainSlash] : "/";
        if (!string.Equals(oldDir, mainDir, StringComparison.Ordinal))
        {
            return false;
        }

        string oldLeaf = oldSlash >= 0 ? oldRemotePath[(oldSlash + 1)..] : oldRemotePath;
        return oldLeaf.StartsWith(".", StringComparison.Ordinal) &&
               oldLeaf.EndsWith(".ftpdxold", StringComparison.OrdinalIgnoreCase);
    }
    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private const int MaxScanDepth = 64;

    /// <summary>
    /// 特定フォルダ抽出の区切り文字（ファイル名に使用できない / \ | : * ? &lt; &gt; および , ; 、 に対応）
    /// </summary>
    public static readonly char[] FilterFolderDelimiters =
        { '/', '\\', '|', ':', '*', '?', '<', '>', ',', ';', '、' };

    public static HashSet<string> ParseFilterFolderNames(string? rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        return rawInput
            .Split(FilterFolderDelimiters, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private FtpConnectionInfo? _connInfo;
    private FtpProfile? _negotiatedProfile;
    private FtpEncryptionMode? _establishedEncryptionMode;
    private string _activeSessionId = "";
    private volatile ActiveServerContext? _activeServerContext;
    public ActiveServerContext? ActiveServerContext => _activeServerContext;
    public bool IsReadOnlySession => _activeServerContext?.ProtectionLevel == ServerProtectionLevel.ReadOnly;
    public bool LastListingHiddenFilesMayBeIncomplete { get; private set; }
    public bool LastConnectDeferredAutoRecoveryDueToReadOnly { get; private set; }
    public PendingRecoveryBadgeState LastConnectRecoveryCheckState { get; private set; } = new(PendingRecoveryCheckStatus.Unknown, 0);
    public string? ActiveServerSystemType => _browseClient?.ServerSystemType;

    public void SetActiveServerContext(ActiveServerContext? context) => _activeServerContext = context;

    internal static bool ShouldDeferAutoRecoveryForContext(ActiveServerContext? context)
        => context?.ProtectionLevel == ServerProtectionLevel.ReadOnly;

    internal void EnsureNotReadOnlyOrThrow(string operationName)
    {
        var ctx = _activeServerContext;
        if (ctx != null && ctx.ProtectionLevel == ServerProtectionLevel.ReadOnly)
            throw new ReadOnlyServerBlockedException(operationName, $"{ctx.DisplayName} ({ctx.Host})");
    }

    internal void ValidateUploadGuardAndProtectionOrThrow(
        UploadTransferPlanGuard? planGuard, string targetRemoteDir, IEnumerable<string> localSources,
        UploadBackupConfig? backupConfig, string operationName = "アップロード")
    {
        ValidateUploadGuardAndProtectionMultiRemoteOrThrow(planGuard, new[] { targetRemoteDir }, localSources, backupConfig, operationName);
    }

    internal void ValidateUploadGuardAndProtectionMultiRemoteOrThrow(
        UploadTransferPlanGuard? planGuard, IEnumerable<string> targetRemoteDirs, IEnumerable<string> localSources,
        UploadBackupConfig? backupConfig, string operationName = "アップロード")
    {
        EnsureNotReadOnlyOrThrow(operationName);
        var conn = _connInfo ?? throw new InvalidOperationException("サーバーに接続してください。");
        var ctx = _activeServerContext;
        var sourceList = localSources.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        var remoteDirList = targetRemoteDirs
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(NormalizeRemotePath)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (remoteDirList.Count == 0) remoteDirList.Add("/");

        if (planGuard != null)
        {
            var planCheck = ServerProtectionHelper.ValidateTransferPlan(planGuard, _activeSessionId, conn, ctx, remoteDirList, sourceList);
            if (!planCheck.IsValid)
                throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, planCheck.MismatchReason ?? "接続先または転送計画が確認時から変更されたため、誤送信防止のため転送を中止しました。");
        }
        if (ctx != null)
        {
            var wsCheck = ServerProtectionHelper.ValidateWorkspacePaths(ctx, sourceList, remoteDirList);
            if (wsCheck.IsBlocked)
                throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"作業フォルダ保護設定によりアップロードをブロックしました: {wsCheck.ReasonSummary}");
            if (ctx.RequireUploadBackupOnOverwrite)
            {
                if (backupConfig == null || string.IsNullOrWhiteSpace(backupConfig.RootDirectory))
                    throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"この接続先 ({ctx.DisplayName}) では上書き時の自動バックアップが必須に設定されています。PC 側自動バックアップを有効にし、有効な保存先フォルダを指定してから実行してください。");
                if (!backupConfig.AbortOnBackupFailure)
                    throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"この接続先 ({ctx.DisplayName}) ではバックアップ失敗時の安全な転送中断が必須です。");
            }
        }
    }
    private IRemoteStorageClient? _browseClient;
    private readonly SemaphoreSlim _browseLock = new(1, 1);
    private CancellationTokenSource? _keepAliveCts;
    private Task? _keepAliveTask;
    private int _disposed;

    // 421 受信時の動的スロットリング（全ワーカー共有の待機期限 UTC Ticks）
    private long _globalThrottleUntilTicks;
    private readonly LearnedSiteConcurrencyCache _learnedConcurrencyCache = new();
    private readonly SitePerformanceProfileCache _sitePerformanceProfileCache = new();
    private readonly SiteCompressionCapabilityCache _siteCompressionCache = new();
    public TransferPerformanceReport? LastTransferPerformanceReport { get; private set; }
    public bool EnableDetailedPerformanceLog { get; set; } = false;
    public bool EnableAutoCompression { get; set; } = true;
    public event Action<string>? AutoTurboStatusChanged;
    public event Action<TransferLiveMetricsSnapshot>? LivePerformanceMetricsUpdated;
    public int? GetLearnedSiteConcurrencyCap(string siteKey)
        => _learnedConcurrencyCache.TryGetLearnedCap(siteKey, out int cap) ? cap : null;
    public void ResetLearnedConcurrencyCaps(string? siteKey = null)
    {
        _learnedConcurrencyCache.Clear(siteKey);
        _sitePerformanceProfileCache.Clear(siteKey);
        _siteCompressionCache.Clear(siteKey);
    }

    public bool IsConfigured => _connInfo != null;
    public bool SupportsRemoteChmod => _browseClient?.SupportsChmod == true;
    public bool IsConnected => _browseClient?.IsConnected == true;
    public FtpConnectionInfo? ActiveConnectionInfo => _connInfo;
    public string ActiveSessionId => _activeSessionId;
    public string ActiveSiteKey => _connInfo == null ? "" : BuildSiteKey(_connInfo);
    public string ActiveResourceKey => _connInfo == null ? "" : BuildResourceKey(_connInfo);
    public string ActiveConnectionDisplay => _connInfo == null
        ? ""
        : FormatConnectionDisplay(_connInfo);

    /// <summary>
    /// P2-03 (v1.1.36): RFC 3659 §2.3 に従い、FTP の MDTM が返す UTC 時刻 (Kind=Unspecified 含む) を
    /// 端末タイムゾーン分だけ二重減算せずに正確な UTC (DateTimeKind.Utc) として正規化する。
    /// </summary>
    public static DateTime NormalizeFtpMdtmToUtc(DateTime raw)
    {
        if (raw <= DateTime.MinValue) return DateTime.MinValue;
        return raw.Kind switch
        {
            DateTimeKind.Utc => raw,
            DateTimeKind.Local => raw.ToUniversalTime(),
            _ => DateTime.SpecifyKind(raw, DateTimeKind.Utc)
        };
    }

    /// <summary>
    /// P2-03 (v1.1.36): リモート更新日時 (UTC) を端末のローカル時刻へ統一変換して表示用文字列を生成する（WinForms / Avalonia 共通）。
    /// </summary>
    public static string FormatRemoteModifiedForLocalDisplay(DateTime remoteModifiedUtc, string unknownText)
    {
        if (remoteModifiedUtc <= DateTime.MinValue) return unknownText;
        DateTime utc = NormalizeFtpMdtmToUtc(remoteModifiedUtc);
        return utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    }

    /// <summary>
    /// P2-05 (v1.2.6): Core の進捗コールバック引数順 (completed, skipped, failed, total, bytes) から
    /// 処理済み件数 (done) と進捗率 (%) を算出する共通ヘルパー（WinForms / Avalonia 間の引数取り違えを防止）。
    /// </summary>
    public static (int Done, double Percent, int Succeeded, int Skipped, int Failed, int Total) ComputeTransferProgressMetrics(
        int completed,
        int skipped,
        int failed,
        int total)
    {
        int safeCompleted = Math.Max(0, completed);
        int safeSkipped = Math.Max(0, skipped);
        int safeFailed = Math.Max(0, failed);
        int safeTotal = Math.Max(0, total);
        int done = safeCompleted + safeSkipped + safeFailed;
        double pct = safeTotal > 0 ? Math.Clamp(done * 100.0 / safeTotal, 0, 100) : 0;
        return (done, pct, safeCompleted, safeSkipped, safeFailed, safeTotal);
    }

    public static string FormatConnectionDisplay(FtpConnectionInfo info)
    {
        if (info.Encryption.IsS3())
        {
            string ep = S3RemoteStorageClient.NormalizeEndpointHost(info.Host);
            string reg = string.IsNullOrWhiteSpace(info.S3Region) ? "ap-northeast-1" : info.S3Region.Trim();
            string bucket = (info.S3Bucket ?? "").Trim().Trim('/');
            return string.IsNullOrEmpty(bucket)
                ? $"S3://{ep} ({reg})"
                : $"S3://{bucket}@{ep} ({reg})";
        }
        if (info.Encryption.IsWebDav())
        {
            string scheme = info.Encryption == EncryptionOption.WebDavHttp ? "http" : "https";
            string bp = WebDavRemoteStorageClient.NormalizeWebDavBasePath(info.WebDavBasePath);
            string hostPart = $"{scheme}://{info.Host}:{info.Port}{(bp == "/" ? "" : bp)}";
            return string.IsNullOrWhiteSpace(info.User)
                ? $"{hostPart} (WebDAV)"
                : $"{info.User}@{hostPart} (WebDAV)";
        }
        if (info.Encryption.IsSftp())
        {
            return string.IsNullOrWhiteSpace(info.User)
                ? $"{info.Host}:{info.Port} (SFTP)"
                : $"{info.User}@{info.Host}:{info.Port} (SFTP)";
        }
        return string.IsNullOrWhiteSpace(info.User)
            ? $"{info.Host}:{info.Port} ({info.Encryption})"
            : $"{info.User}@{info.Host}:{info.Port} ({info.Encryption})";
    }

    public static string BuildSiteKey(FtpConnectionInfo info)
    {
        if (info.Encryption.IsFtpFamily())
        {
            return BuildSiteKey(info.Host, info.Port, info.User, info.Encryption);
        }
        if (info.Encryption.IsWebDav())
        {
            string bp = WebDavRemoteStorageClient.NormalizeWebDavBasePath(info.WebDavBasePath);
            return $"{BuildResourceKey(info)}|bp:{bp.Length}:{bp}|{(int)info.Encryption}";
        }
        if (info.Encryption.IsS3())
        {
            string bucket = (info.S3Bucket ?? "").Trim().Trim('/');
            return $"{BuildResourceKey(info)}|bk:{bucket.Length}:{bucket}|{(int)info.Encryption}";
        }
        return $"{BuildResourceKey(info)}|{(int)info.Encryption}";
    }

    public static string BuildResourceKey(FtpConnectionInfo info)
    {
        if (info.Encryption.IsFtpFamily())
        {
            return BuildResourceKey(info.Host, info.Port, info.User);
        }
        if (info.Encryption.IsSftp())
        {
            string h = info.Host.Trim().ToLowerInvariant();
            string u = (info.User ?? "").Trim();
            return $"sftp:{h.Length}:{h}|{info.Port}|{u.Length}:{u}";
        }
        if (info.Encryption.IsWebDav())
        {
            string scheme = info.Encryption == EncryptionOption.WebDavHttp ? "http" : "https";
            string h = WebDavRemoteStorageClient.NormalizeHostOnly(info.Host).ToLowerInvariant();
            string u = (info.User ?? "").Trim();
            return $"webdav:{scheme}:{h.Length}:{h}|{info.Port}|{u.Length}:{u}";
        }
        if (info.Encryption.IsS3())
        {
            string scheme = info.S3UseHttp ? "http" : "https";
            string ep = S3RemoteStorageClient.NormalizeEndpointHost(info.Host).ToLowerInvariant();
            string reg = (string.IsNullOrWhiteSpace(info.S3Region) ? "ap-northeast-1" : info.S3Region.Trim()).ToLowerInvariant();
            string ak = (info.User ?? "").Trim();
            return $"s3:{scheme}:{ep.Length}:{ep}|{info.Port}|{reg.Length}:{reg}|{ak.Length}:{ak}";
        }
        return BuildResourceKey(info.Host, info.Port, info.User);
    }

    public static string ToCanonicalRemotePath(FtpConnectionInfo info, string virtualRemotePath)
    {
        string exact = ValidateExactRemotePath(virtualRemotePath);
        if (info.Encryption.IsS3())
        {
            string bucket = (info.S3Bucket ?? "").Trim().Trim('/');
            if (string.IsNullOrEmpty(bucket)) return exact;
            return exact == "/" ? $"/{bucket}" : $"/{bucket}{exact}";
        }
        if (info.Encryption.IsWebDav())
        {
            string bp = WebDavRemoteStorageClient.NormalizeWebDavBasePath(info.WebDavBasePath);
            if (bp == "/") return exact;
            return exact == "/" ? bp : $"{bp}{exact}";
        }
        return exact;
    }

    public static bool TryToVirtualRemotePath(FtpConnectionInfo info, string canonicalRemotePath, out string virtualRemotePath)
    {
        virtualRemotePath = "";
        if (string.IsNullOrWhiteSpace(canonicalRemotePath)) return false;
        string exact = ValidateExactRemotePath(canonicalRemotePath);

        if (info.Encryption.IsS3())
        {
            string bucket = (info.S3Bucket ?? "").Trim().Trim('/');
            if (string.IsNullOrEmpty(bucket))
            {
                virtualRemotePath = exact;
                return true;
            }
            string prefix = $"/{bucket}";
            if (string.Equals(exact, prefix, StringComparison.Ordinal))
            {
                virtualRemotePath = "/";
                return true;
            }
            if (exact.StartsWith(prefix + "/", StringComparison.Ordinal))
            {
                virtualRemotePath = exact[prefix.Length..];
                return true;
            }
            return false;
        }

        if (info.Encryption.IsWebDav())
        {
            string bp = WebDavRemoteStorageClient.NormalizeWebDavBasePath(info.WebDavBasePath);
            if (bp == "/")
            {
                virtualRemotePath = exact;
                return true;
            }
            if (string.Equals(exact, bp, StringComparison.Ordinal))
            {
                virtualRemotePath = "/";
                return true;
            }
            if (exact.StartsWith(bp + "/", StringComparison.Ordinal))
            {
                virtualRemotePath = exact[bp.Length..];
                return true;
            }
            return false;
        }

        virtualRemotePath = exact;
        return true;
    }

    /// <summary>
    /// P1-01 (v0.9.2): S3 バケット指定・WebDAV ベースパス指定における正規パスの先頭プレフィックス（例: "/prod", "/dav"）を返す。
    /// FTP / SFTP / バケット未指定 S3 / ルート WebDAV では空文字を返す。
    /// </summary>
    internal static string GetCanonicalRemotePrefixBase(FtpConnectionInfo? info)
    {
        if (info == null) return "";
        if (info.Encryption.IsS3())
        {
            string bucket = (info.S3Bucket ?? "").Trim().Trim('/');
            return string.IsNullOrEmpty(bucket) ? "" : $"/{bucket}";
        }
        if (info.Encryption.IsWebDav())
        {
            string bp = WebDavRemoteStorageClient.NormalizeWebDavBasePath(info.WebDavBasePath);
            return bp == "/" ? "" : bp;
        }
        return "";
    }

    private static string ResolveClientPathOrThrow(FtpConnectionInfo info, string canonicalPath)
    {
        if (TryToVirtualRemotePath(info, canonicalPath, out string virtualPath))
        {
            return virtualPath;
        }
        throw new IOException($"対象パス ({canonicalPath}) は現在の接続スコープ ({FormatConnectionDisplay(info)}) 外のため操作できません。");
    }

    /// <summary>
    /// P1-01: 失敗ジョブ誤再送防止用の接続識別キー（ホスト名のみ大小無視、ユーザー名Ordinal厳密区別＋接続方式）。
    /// </summary>
    public static string BuildSiteKey(string host, int port, string user, EncryptionOption encryption = EncryptionOption.Auto)
    {
        string normHost = host.Trim().ToLowerInvariant();
        string normUser = user.Trim();
        if (normHost.Contains('|') || normUser.Contains('|') || normHost.StartsWith("v2:", StringComparison.OrdinalIgnoreCase))
        {
            return $"v2:{normHost.Length}:{normHost}|{port}|{normUser.Length}:{normUser}|{(int)encryption}";
        }
        return $"{normHost}|{port}|{normUser}|{(int)encryption}";
    }

    /// <summary>
    /// P2-14 / P2-04: リモートリソース排他・復旧ジャーナル・ダウンロード所有権用の資源識別キー。
    /// ホスト名やユーザー名に '|' や 'v2:' プレフィックスが含まれる場合は長さプレフィックス付き構造化キーを生成し衝突を根絶する。
    /// </summary>
    public static string BuildResourceKey(string host, int port, string user)
    {
        string normHost = host.Trim().ToLowerInvariant();
        string normUser = user.Trim();
        if (normHost.Contains('|') || normUser.Contains('|') || normHost.StartsWith("v2:", StringComparison.OrdinalIgnoreCase))
        {
            return $"v2:{normHost.Length}:{normHost}|{port}|{normUser.Length}:{normUser}";
        }
        return $"{normHost}|{port}|{normUser}";
    }

    internal static string BuildLegacyResourceKey(string host, int port, string user)
        => $"{host.Trim().ToLowerInvariant()}|{port}|{user.Trim()}";

    internal static bool TryDecodeStructuredResourceKey(string? resourceKey, out string host, out int port, out string user)
    {
        host = "";
        port = 0;
        user = "";
        if (string.IsNullOrWhiteSpace(resourceKey) || !resourceKey.StartsWith("v2:", StringComparison.Ordinal))
        {
            return false;
        }

        int idx = 3;
        int colon1 = resourceKey.IndexOf(':', idx);
        if (colon1 <= idx || !int.TryParse(resourceKey[idx..colon1], out int hostLen) || hostLen < 0) return false;
        int hostStart = colon1 + 1;
        if (hostStart + hostLen >= resourceKey.Length || resourceKey[hostStart + hostLen] != '|') return false;
        string parsedHost = resourceKey.Substring(hostStart, hostLen);

        int portStart = hostStart + hostLen + 1;
        int pipe2 = resourceKey.IndexOf('|', portStart);
        if (pipe2 <= portStart || !int.TryParse(resourceKey[portStart..pipe2], out int parsedPort) || parsedPort < 0) return false;

        int uLenStart = pipe2 + 1;
        int colon2 = resourceKey.IndexOf(':', uLenStart);
        if (colon2 <= uLenStart || !int.TryParse(resourceKey[uLenStart..colon2], out int userLen) || userLen < 0) return false;
        int userStart = colon2 + 1;
        if (userStart + userLen != resourceKey.Length) return false;
        string parsedUser = resourceKey.Substring(userStart, userLen);

        host = parsedHost;
        port = parsedPort;
        user = parsedUser;
        return true;
    }

    public event Action<string>? ConnectionStateChanged;

    private static void ValidateConnectionInfo(FtpConnectionInfo info)
    {
        if (string.IsNullOrWhiteSpace(info.Host) || info.Host.Any(c => c is '\r' or '\n' or '\0' || char.IsControl(c)))
            throw new ArgumentException("ホスト名／エンドポイントに無効な制御文字が含まれています。", nameof(info));
        if ((info.User ?? "").Any(c => c is '\r' or '\n' or '\0'))
            throw new ArgumentException("ユーザー名／アクセスキーに無効な改行または制御文字が含まれています。", nameof(info));
        if (info.Port < 1 || info.Port > 65535)
            throw new ArgumentOutOfRangeException(nameof(info), "ポート番号は 1〜65535 の範囲で指定してください。");
        if (info.Encryption.IsWebDav() && (info.WebDavBasePath ?? "").Any(c => c is '\r' or '\n' or '\0' || char.IsControl(c)))
            throw new ArgumentException("WebDAV ベースパスに無効な制御文字が含まれています。", nameof(info));
        if (info.Encryption.IsS3())
        {
            if (string.IsNullOrWhiteSpace(info.User) || string.IsNullOrWhiteSpace(info.Password))
                throw new ArgumentException("Amazon S3 接続には Access Key ID と Secret Access Key が必要です。", nameof(info));
            if ((info.S3Region ?? "").Any(c => c is '\r' or '\n' or '\0' || char.IsControl(c)))
                throw new ArgumentException("S3 リージョン名に無効な制御文字が含まれています。", nameof(info));
            if ((info.S3Bucket ?? "").Any(c => c is '\r' or '\n' or '\0' || char.IsControl(c)))
                throw new ArgumentException("S3 バケット名に無効な制御文字が含まれています。", nameof(info));
        }
        if (info.Encryption.IsSftp() && !string.IsNullOrWhiteSpace(info.SftpPrivateKeyPath) &&
            info.SftpPrivateKeyPath.Any(c => c is '\r' or '\n' or '\0' || char.IsControl(c)))
            throw new ArgumentException("SFTP 秘密鍵パスに無効な制御文字が含まれています。", nameof(info));
    }

    internal static AsyncFtpClient CreateRawFtpClient(FtpConnectionInfo info)
    {
        ValidateConnectionInfo(info);
        var client = new AsyncFtpClient(info.Host, info.User, info.Password, info.Port);
        client.Config.ConnectTimeout = 10000;
        client.Config.ReadTimeout = 30000;
        client.Config.DataConnectionConnectTimeout = 10000;
        client.Config.DataConnectionReadTimeout = 30000;
        client.Config.RetryAttempts = 0; // 自前の指数バックオフ＋ジッター制御を使用
        client.Config.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13; // SSL3 / TLS 1.0 / 1.1 ダウングレード防止
        client.Config.ValidateAnyCertificate = info.AllowInvalidCert;
        client.Config.EncryptionMode = info.Encryption switch
        {
            EncryptionOption.PlainFtp => FtpEncryptionMode.None,
            EncryptionOption.ExplicitFtps => FtpEncryptionMode.Explicit,
            EncryptionOption.ImplicitFtps => FtpEncryptionMode.Implicit,
            _ => FtpEncryptionMode.Auto
        };
        return client;
    }

    private static IRemoteStorageClient CreateClient(
        FtpConnectionInfo info,
        bool preferCompression = false,
        bool preferDownloadCompression = false,
        Action<string>? onCompressionFallback = null,
        Action<string, long, long>? onDownloadCompressionObserved = null,
        Action<string, long, long, bool>? onDownloadCompressionObservedDetailed = null,
        Func<bool>? shouldAllowDownloadCompression = null,
        Action? onAppliedStandardSwitch = null,
        Func<bool>? tryBeginWebDavCompressedRequest = null,
        Action? onEndWebDavCompressedRequest = null)
    {
        ValidateConnectionInfo(info);
        if (info.Encryption.IsSftp()) return new SftpRemoteStorageClient(info, preferCompression, onCompressionFallback);
        if (info.Encryption.IsWebDav())
            return new WebDavRemoteStorageClient(
                info,
                preferDownloadCompression,
                onDownloadCompressionObserved,
                onDownloadCompressionObservedDetailed,
                shouldAllowDownloadCompression,
                onCompressionFallback,
                onAppliedStandardSwitch,
                tryBeginWebDavCompressedRequest,
                onEndWebDavCompressedRequest);
        if (info.Encryption.IsS3()) return new S3RemoteStorageClient(info);
        return new FtpRemoteStorageClient(info);
    }

    private static Task<FtpProfile?> ConnectClientAsync(
        IRemoteStorageClient client,
        FtpConnectionInfo info,
        FtpProfile? cachedProfile,
        CancellationToken ct,
        FtpEncryptionMode? lockedEncryptionMode = null,
        Func<SftpHostKeyPromptInfo, bool>? confirmSftpHostKey = null,
        Action<string>? log = null,
        Func<AutoFtpPlaintextFallbackPromptInfo, Task<bool>>? confirmPlaintextFallback = null)
        => client.ConnectAsync(info, cachedProfile, ct, lockedEncryptionMode, confirmSftpHostKey, log, confirmPlaintextFallback);

    internal readonly record struct AutoFtpAttemptCandidate(
        FtpEncryptionMode EncryptionMode,
        FtpDataConnectionType DataConnectionType,
        string Label);

    /// <summary>
    /// v1.1.24: 自動選択 (EncryptionOption.Auto) 時の接続候補順序を生成する。
    /// ポート 990 は Implicit FTPS 優先、標準ポート 21 等は Explicit FTPS (AutoPassive -> PASV) を先に検証し、
    /// データチャネル（フォルダ一覧取得）まで正常動作しない場合のみ Plain FTP (AutoPassive -> PASV) へフォールバックする。
    /// </summary>
    internal static IReadOnlyList<AutoFtpAttemptCandidate> BuildAutoConnectCandidates(int port)
    {
        if (port == 990)
        {
            return new[]
            {
                new AutoFtpAttemptCandidate(FtpEncryptionMode.Implicit, FtpDataConnectionType.AutoPassive, "Implicit FTPS (AutoPassive)"),
                new AutoFtpAttemptCandidate(FtpEncryptionMode.Implicit, FtpDataConnectionType.PASV, "Implicit FTPS (PASV)"),
                new AutoFtpAttemptCandidate(FtpEncryptionMode.Explicit, FtpDataConnectionType.AutoPassive, "Explicit FTPS (AutoPassive)"),
                new AutoFtpAttemptCandidate(FtpEncryptionMode.Explicit, FtpDataConnectionType.PASV, "Explicit FTPS (PASV)"),
                new AutoFtpAttemptCandidate(FtpEncryptionMode.None, FtpDataConnectionType.AutoPassive, "Plain FTP (AutoPassive)"),
                new AutoFtpAttemptCandidate(FtpEncryptionMode.None, FtpDataConnectionType.PASV, "Plain FTP (PASV)")
            };
        }

        // P1-01 / P2-01 (v1.1.29): すべての暗号化候補を必ず平文 FTP 候補より先に検証し、
        // 21・990 以外のポートでも Implicit FTPS (AutoPassive / PASV) の双方を含める。
        var list = new List<AutoFtpAttemptCandidate>
        {
            new(FtpEncryptionMode.Explicit, FtpDataConnectionType.AutoPassive, "Explicit FTPS (AutoPassive)"),
            new(FtpEncryptionMode.Explicit, FtpDataConnectionType.PASV, "Explicit FTPS (PASV)")
        };

        if (port != 21)
        {
            list.Add(new AutoFtpAttemptCandidate(FtpEncryptionMode.Implicit, FtpDataConnectionType.AutoPassive, "Implicit FTPS (AutoPassive)"));
            list.Add(new AutoFtpAttemptCandidate(FtpEncryptionMode.Implicit, FtpDataConnectionType.PASV, "Implicit FTPS (PASV)"));
        }

        list.Add(new AutoFtpAttemptCandidate(FtpEncryptionMode.None, FtpDataConnectionType.AutoPassive, "Plain FTP (AutoPassive)"));
        list.Add(new AutoFtpAttemptCandidate(FtpEncryptionMode.None, FtpDataConnectionType.PASV, "Plain FTP (PASV)"));
        return list;
    }

    /// <summary>
    /// v1.1.24: 明確な認証失敗 (FTP 530 / ユーザー名・パスワード不一致) かを判定する。
    /// 暗号化セッション上で明確に認証拒否された場合は、パスワードを平文 FTP へ流さず即座にエラー停止する。
    /// </summary>
    internal static bool IsDefinitiveFtpAuthenticationFailure(Exception ex)
    {
        for (Exception? cur = ex; cur != null; cur = cur.InnerException)
        {
            if (cur is FtpAuthenticationException authEx)
            {
                string code = (authEx.CompletionCode ?? "").Trim();
                if (code == "530") return true;
                string m = authEx.Message ?? "";
                if (m.Contains("530", StringComparison.Ordinal) ||
                    m.Contains("Login incorrect", StringComparison.OrdinalIgnoreCase) ||
                    m.Contains("Authentication failed", StringComparison.OrdinalIgnoreCase) ||
                    m.Contains("Invalid credentials", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            if (cur is FtpCommandException cmdEx && string.Equals((cmdEx.CompletionCode ?? "").Trim(), "530", StringComparison.Ordinal))
            {
                string m = cmdEx.Message ?? "";
                // TLS 強制サーバーで平文ログイン時に返る 530 ("Non-anonymous sessions must use encryption" 等) は認証失敗ではなくポリシー拒否
                bool isTlsPolicyOnly =
                    m.Contains("TLS", StringComparison.OrdinalIgnoreCase) ||
                    m.Contains("SSL", StringComparison.OrdinalIgnoreCase) ||
                    m.Contains("encrypt", StringComparison.OrdinalIgnoreCase) ||
                    m.Contains("secure", StringComparison.OrdinalIgnoreCase);
                if (!isTlsPolicyOnly) return true;
            }
        }
        return false;
    }

    /// <summary>
    /// v1.1.24: 候補リストを順に試行し、「ログイン」だけでなく「フォルダ一覧の取得（データチャネル＆操作権限）」まで
    /// 実際に成功した最適な接続方式を選択する共通コア。
    /// </summary>
    /// <summary>
    /// P2-01 (v1.1.26): FluentFTP 52.1.0 の GetListing() が空フォルダー対応として 550 等を吸収したり
    /// データ接続例外を内部処理して空配列を返したケースを厳密に見分け、
    /// 正常完了した空フォルダー (226/250 または明確な空フォルダ 550) と、権限拒否 550・データ接続失敗を区別する。
    /// </summary>
    /// <summary>
    /// P1-01 (v1.1.30): FluentFTP 52.1.0 の LastReplies は最新の応答を先頭 (index 0) に格納する降順 (newest-first) のため、
    /// 古い順（時系列順: oldest-first）へ正規化してから一覧完了応答を検証する。
    /// </summary>
    internal static List<(string Code, string Message)> NormalizeFluentFtpLastRepliesChronological(
        IReadOnlyList<FtpReply>? newestFirstReplies)
    {
        var chronological = new List<(string Code, string Message)>();
        if (newestFirstReplies == null || newestFirstReplies.Count == 0)
        {
            return chronological;
        }
        for (int i = newestFirstReplies.Count - 1; i >= 0; i--)
        {
            var r = newestFirstReplies[i];
            string code = (r.Code ?? "").Trim();
            string msg = (r.Message ?? "").Trim();
            if (!string.IsNullOrEmpty(code) || !string.IsNullOrEmpty(msg))
            {
                chronological.Add((code, msg));
            }
        }
        return chronological;
    }

    internal static void ValidateFluentFtpListingClientOutcome(
        AsyncFtpClient client,
        int itemCount,
        bool throwProtocolRejectionOn5xx = false)
    {
        var chronologicalReplies = NormalizeFluentFtpLastRepliesChronological(client.LastReplies);
        ValidateAutoConnectListingOutcome(
            chronologicalReplies,
            client.LastReply.Code,
            client.LastReply.Message,
            itemCount,
            client.IsConnected,
            throwProtocolRejectionOn5xx);
    }

    internal static void ValidateAutoConnectListingOutcome(
        IReadOnlyList<(string Code, string Message)> repliesDuringListing,
        string? lastReplyCode,
        string? lastReplyMessage,
        int itemCount,
        bool isConnected,
        bool throwProtocolRejectionOn5xx = false)
    {
        if (!isConnected)
        {
            throw new IOException("フォルダ一覧の確認中にサーバーとの接続が切断されました。");
        }

        var replies = new List<(string Code, string Message)>();
        if (repliesDuringListing != null && repliesDuringListing.Count > 0)
        {
            foreach (var r in repliesDuringListing)
            {
                string c = (r.Code ?? "").Trim();
                string m = (r.Message ?? "").Trim();
                if (!string.IsNullOrEmpty(c) || !string.IsNullOrEmpty(m))
                {
                    replies.Add((c, m));
                }
            }
        }
        if (replies.Count == 0)
        {
            string lc = (lastReplyCode ?? "").Trim();
            string lm = (lastReplyMessage ?? "").Trim();
            if (!string.IsNullOrEmpty(lc) || !string.IsNullOrEmpty(lm))
            {
                replies.Add((lc, lm));
            }
        }

        if (replies.Count == 0)
        {
            throw new IOException("フォルダ一覧の完了応答をサーバーから確認できませんでした（データ接続またはコマンド応答の異常）。");
        }

        // P2-01 (v1.1.29): 応答列を時系列に追跡し、先行する EPSV/MLSD 拒否 (500/502/522 等) の後に
        // PASV (227) ＋ LIST (125/150 -> 226/250) で正常回復・完了したケースを正当に受理する。
        // 一方で 550 権限拒否のあとに CWD 復元 (250) だけが返るケースや、150 のまま 426/未完了で終わったケースは確実に拒否する。
        bool dataOpened = false;
        bool transferCompleted = false;
        bool unambiguousEmpty550 = false;
        (string Code, string Message)? lastError = null;
        (string Code, string Message)? errorAfterCompletion = null;

        foreach (var (code, msg) in replies)
        {
            if (code.Length == 0) continue;

            if (code == "125" || code == "150")
            {
                dataOpened = true;
                transferCompleted = false;
                unambiguousEmpty550 = false;
                errorAfterCompletion = null;
                continue;
            }

            if (code == "226")
            {
                // RFC 959: 226 はデータ転送完了専用応答（CWD 等では返らない）
                transferCompleted = true;
                dataOpened = false;
                errorAfterCompletion = null;
                continue;
            }

            if (code == "250")
            {
                // 125/150 の直後に返る 250 のみデータ転送完了として受理し、単独の 250 (CWD 等) は完了とみなさない
                if (dataOpened)
                {
                    transferCompleted = true;
                    dataOpened = false;
                    errorAfterCompletion = null;
                }
                continue;
            }

            if (code[0] == '4' || code[0] == '5')
            {
                if (code == "550" && itemCount == 0 && IsUnambiguousEmptyDirectory550Message(msg))
                {
                    unambiguousEmpty550 = true;
                    dataOpened = false;
                    errorAfterCompletion = null;
                    continue;
                }

                dataOpened = false;
                lastError = (code, msg);
                if (transferCompleted || unambiguousEmpty550)
                {
                    errorAfterCompletion = (code, msg);
                    transferCompleted = false;
                    unambiguousEmpty550 = false;
                }
            }
        }

        if ((transferCompleted || unambiguousEmpty550) && !dataOpened && errorAfterCompletion == null)
        {
            return;
        }

        if (lastError.HasValue)
        {
            string errMsg = $"フォルダ一覧の取得がサーバーから拒否または失敗しました ({lastError.Value.Code} {lastError.Value.Message})。";
            var cat = ClassifyFtpListingResponse(lastError.Value.Code, lastError.Value.Message);
            if (throwProtocolRejectionOn5xx &&
                (lastError.Value.Code.StartsWith('5') ||
                 (lastError.Value.Code == "450" && cat is FtpListingResponseCategory.EmptyDirectory or FtpListingResponseCategory.PathNotFound)))
            {
                throw new RemoteProtocolRejectionException(lastError.Value.Code, errMsg);
            }
            throw new IOException(errMsg);
        }

        var last = replies[^1];
        throw new IOException($"フォルダ一覧のデータ転送完了応答 (226/250) を確認できませんでした (最終応答: {last.Code} {last.Message})。");
    }

    internal static bool IsUnambiguousEmptyDirectory550Message(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        string m = message.Trim();

        string[] rejectKeywords =
        {
            "permission", "denied", "access", "forbidden", "not allowed", "unauthorized",
            "failed", "cannot", "can't", "unable", "invalid", "error", "not recognized",
            "no such file or directory", "not found", "doesn't exist", "does not exist"
        };
        foreach (string rk in rejectKeywords)
        {
            if (m.Contains(rk, StringComparison.OrdinalIgnoreCase)) return false;
        }

        return m.Contains("no files found", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("empty directory", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("no files in directory", StringComparison.OrdinalIgnoreCase) ||
               m.Equals("no files", StringComparison.OrdinalIgnoreCase) ||
               m.Equals("no files.", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// P2-01 / P2-02 (v1.4.5): FTP サーバーのディレクトリ一覧・存在照会応答を
    /// 「空フォルダ」「パス不在」「権限・アクセス拒否」「非対応・構文エラー」「一時障害」「判定不能」の 6 状態へ統一分類する。
    /// ・権限拒否 (550 Permission denied / Failed to open directory 等) や曖昧な文言 ("cannot be listed") を
    ///   決して「パス不在」や「空フォルダ」へ誤分類しない。
    /// </summary>
    internal static FtpListingResponseCategory ClassifyFtpListingResponse(string? code, string? message)
    {
        string c = (code ?? "").Trim();
        string m = (message ?? "").Trim();
        if (c.Length == 0) return FtpListingResponseCategory.Unknown;

        // 1. データ接続・一時障害コード (421/425/426/451/452) は "425 Can't open data connection." 等を誤って権限拒否にしないよう最優先判定
        if (c is "421" or "425" or "426" or "451" or "452")
            return FtpListingResponseCategory.TransientOrServerError;

        if (m.Contains("data connection", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("data channel", StringComparison.OrdinalIgnoreCase))
            return FtpListingResponseCategory.TransientOrServerError;

        // 2. 権限・アクセス拒否は不在・空フォルダより優先検出し、絶対に不在や空フォルダ扱いしない
        string[] permissionKeywords =
        {
            "permission", "denied", "access", "forbidden", "not allowed", "unauthorized",
            "cannot open", "can't open", "failed to open", "not permitted"
        };
        foreach (string pk in permissionKeywords)
        {
            if (m.Contains(pk, StringComparison.OrdinalIgnoreCase))
                return FtpListingResponseCategory.PermissionOrAccessDenied;
        }

        string[] transientKeywords =
        {
            "temporar", "busy", "locked", "timeout", "timed out", "too many", "limit",
            "quota", "try again", "unavailable", "aborted", "reset", "closed", "broken"
        };
        if (c.StartsWith('4'))
        {
            foreach (string tk in transientKeywords)
            {
                if (m.Contains(tk, StringComparison.OrdinalIgnoreCase))
                    return FtpListingResponseCategory.TransientOrServerError;
            }
        }

        // 3. コマンド非対応・オプション非対応・構文エラー
        if (c is "500" or "502" or "504")
            return FtpListingResponseCategory.UnsupportedOrSyntax;

        string[] unsupportedKeywords =
        {
            "not implemented", "not supported", "not recognized", "unknown command",
            "syntax error", "invalid option", "unrecognized option"
        };
        foreach (string uk in unsupportedKeywords)
        {
            if (m.Contains(uk, StringComparison.OrdinalIgnoreCase))
                return FtpListingResponseCategory.UnsupportedOrSyntax;
        }

        // 4. 明確な空ディレクトリ応答 (550 / ProFTPD 450)
        if (c is "550" or "450")
        {
            // Wrap されたエラー文 ("... (450 No files found)。") にも対応するため、括弧内や文末の文言を抽出判定
            bool hasNoFilesMsg =
                IsUnambiguousEmptyDirectory550Message(m) ||
                (!m.Contains("no such file", StringComparison.OrdinalIgnoreCase) &&
                 !m.Contains("no such directory", StringComparison.OrdinalIgnoreCase) &&
                 !m.Contains("not found", StringComparison.OrdinalIgnoreCase) &&
                 !m.Contains("does not exist", StringComparison.OrdinalIgnoreCase) &&
                 !m.Contains("doesn't exist", StringComparison.OrdinalIgnoreCase) &&
                 (m.Contains("no files found", StringComparison.OrdinalIgnoreCase) ||
                  m.Contains("empty directory", StringComparison.OrdinalIgnoreCase) ||
                  m.Contains("no files in directory", StringComparison.OrdinalIgnoreCase)));
            if (hasNoFilesMsg)
                return FtpListingResponseCategory.EmptyDirectory;
        }

        // 5. 明確なパス不在応答 (550 / 501 / 553 / ProFTPD 450) — 曖昧な "cannot be listed" は除外
        if (c is "550" or "501" or "553" or "450")
        {
            bool explicitMissing =
                m.Contains("no such file", StringComparison.OrdinalIgnoreCase) ||
                m.Contains("no such directory", StringComparison.OrdinalIgnoreCase) ||
                m.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
                m.Contains("doesn't exist", StringComparison.OrdinalIgnoreCase) ||
                m.Contains("does not exist", StringComparison.OrdinalIgnoreCase) ||
                m.Contains("cannot find", StringComparison.OrdinalIgnoreCase) ||
                m.Contains("can't find", StringComparison.OrdinalIgnoreCase) ||
                m.Contains("invalid path", StringComparison.OrdinalIgnoreCase) ||
                m.Contains("invalid directory", StringComparison.OrdinalIgnoreCase) ||
                m.Contains("file unavailable", StringComparison.OrdinalIgnoreCase);
            if (explicitMissing)
                return FtpListingResponseCategory.PathNotFound;
        }

        return FtpListingResponseCategory.Unknown;
    }

    internal static FtpListingResponseCategory ClassifyFtpListingException(Exception ex)
    {
        var rej = FindRemoteProtocolRejectionException(ex);
        if (rej != null)
            return ClassifyFtpListingResponse(rej.StatusCode, rej.Message);

        var ftpEx = FindFtpCommandException(ex);
        if (ftpEx != null)
            return ClassifyFtpListingResponse(ftpEx.CompletionCode, ftpEx.Message);

        return FtpListingResponseCategory.Unknown;
    }

    internal static bool IsUnambiguousMissingOrEmpty450Message(string? message)
        => ClassifyFtpListingResponse("450", message) is FtpListingResponseCategory.EmptyDirectory or FtpListingResponseCategory.PathNotFound;

    internal static bool IsUnambiguousEmptyList450Exception(Exception ex)
        => ClassifyFtpListingException(ex) == FtpListingResponseCategory.EmptyDirectory &&
           (string.Equals(FindRemoteProtocolRejectionException(ex)?.StatusCode?.Trim(), "450", StringComparison.Ordinal) ||
            string.Equals(FindFtpCommandException(ex)?.CompletionCode?.Trim(), "450", StringComparison.Ordinal));

    /// <summary>
    /// P2-02 (v1.4.5): 接続時初期確認・通常閲覧・再帰 CHMOD 等の共通一覧検証ヘルパー。
    /// ProFTPD 等が既存の空フォルダに対して "450 No files found" 等を返した場合、
    /// DirectoryExists(remotePath) で実在フォルダであることを厳格確認できた場合のみ正常な空一覧として受理し、
    /// 不在フォルダや権限拒否では引き続き例外を送出する。
    /// </summary>
    internal static async Task<FtpListItem[]> ValidateAndFinalizeFtpListingOutcomeAsync(
        string remotePath,
        FtpListItem[] items,
        Action validateListingOutcome,
        Func<string, CancellationToken, Task<bool>> verifyDirectoryExistsAsync,
        CancellationToken ct)
    {
        try
        {
            validateListingOutcome();
            return items;
        }
        catch (Exception ex) when (items.Length == 0 && ClassifyFtpListingException(ex) == FtpListingResponseCategory.EmptyDirectory)
        {
            bool dirExists = false;
            try
            {
                dirExists = await verifyDirectoryExistsAsync(remotePath, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                dirExists = false;
            }

            if (dirExists)
            {
                return Array.Empty<FtpListItem>();
            }
            throw;
        }
    }

    /// <summary>
    /// P1-01 (v1.1.26): 接続・認証フェーズ (tryConnectAndLoginAsync) と一覧取得検証フェーズ (verifyListingAsync) を
    /// 構造的に分離した 2 段階自動選択コア。
    /// FTPS で認証に成功した後に一覧取得で失敗した場合、以降の自動リトライは暗号化候補のみに限定し、
    /// 平文 FTP 候補へ進む前に必ず利用者の明示確認を求める（確認未指定・拒否時は平文送信せず即中止）。
    /// </summary>
    internal static async Task<AutoFtpAttemptCandidate> SelectWorkingAutoCandidateAsync(
        IReadOnlyList<AutoFtpAttemptCandidate> candidates,
        Func<AutoFtpAttemptCandidate, CancellationToken, Task> tryConnectAndLoginAsync,
        Func<AutoFtpAttemptCandidate, CancellationToken, Task> verifyListingAsync,
        CancellationToken ct,
        Action<string>? log = null,
        Func<AutoFtpPlaintextFallbackPromptInfo, Task<bool>>? confirmPlaintextFallback = null,
        FtpConnectionInfo? connectionInfoForPrompt = null)
    {
        var (_, selected) = await SelectWorkingAutoResourceAsync(
            candidates,
            async (cand, token) =>
            {
                await tryConnectAndLoginAsync(cand, token);
                return cand;
            },
            async (_, cand, token) => await verifyListingAsync(cand, token),
            disposeResourceAsync: null,
            ct,
            log,
            confirmPlaintextFallback,
            connectionInfoForPrompt);
        return selected;
    }

    internal static async Task<(TResource Resource, AutoFtpAttemptCandidate Selected)> SelectWorkingAutoResourceAsync<TResource>(
        IReadOnlyList<AutoFtpAttemptCandidate> candidates,
        Func<AutoFtpAttemptCandidate, CancellationToken, Task<TResource>> tryConnectAndLoginAsync,
        Func<TResource, AutoFtpAttemptCandidate, CancellationToken, Task> verifyListingAsync,
        Func<TResource, Task>? disposeResourceAsync,
        CancellationToken ct,
        Action<string>? log = null,
        Func<AutoFtpPlaintextFallbackPromptInfo, Task<bool>>? confirmPlaintextFallback = null,
        FtpConnectionInfo? connectionInfoForPrompt = null)
    {
        var failures = new List<string>(candidates.Count);
        Exception? lastEx = null;
        bool attemptedEncrypted = false;
        string lastEncryptedMethod = "";
        string lastEncryptedFailure = "";
        bool plaintextFallbackConfirmed = false;

        foreach (var cand in candidates)
        {
            ct.ThrowIfCancellationRequested();

            // P1-01 (v1.1.29): 自動接続ですべての暗号化 (FTPS) 候補が失敗した場合
            // （AUTH TLS 拒否、認証後の PBSZ/PROT P 失敗、データチャネル一覧取得失敗のすべてを含む）、
            // 平文 FTP へ認証情報を送信する前に必ず利用者の明示同意を必須化する（未指定・拒否時は即中止）。
            if (cand.EncryptionMode == FtpEncryptionMode.None && attemptedEncrypted && !plaintextFallbackConfirmed)
            {
                if (confirmPlaintextFallback == null)
                {
                    string blockedMsg =
                        $"暗号化接続 ({lastEncryptedMethod}) に失敗しました ({lastEncryptedFailure})。" +
                        "認証情報の無断平文送信を防ぐため、平文 FTP への自動切替を中止しました。";
                    log?.Invoke($"[自動接続・安全停止] {blockedMsg}");
                    throw new IOException(blockedMsg, lastEx);
                }

                var promptInfo = new AutoFtpPlaintextFallbackPromptInfo(
                    Host: connectionInfoForPrompt?.Host ?? "",
                    Port: connectionInfoForPrompt?.Port ?? 21,
                    User: connectionInfoForPrompt?.User ?? "",
                    LastEncryptedMethod: lastEncryptedMethod,
                    EncryptedFailureReason: lastEncryptedFailure);

                bool userApproved = await confirmPlaintextFallback(promptInfo);
                if (!userApproved)
                {
                    string cancelMsg =
                        $"暗号化接続 ({lastEncryptedMethod}) に失敗しました ({lastEncryptedFailure})。" +
                        "平文 FTP への切替が許可されなかったため接続を中止しました。";
                    log?.Invoke($"[自動接続・中止] {cancelMsg}");
                    throw new IOException(cancelMsg, lastEx);
                }

                plaintextFallbackConfirmed = true;
                log?.Invoke("[自動接続] 利用者の明示承認により、平文 FTP 候補での接続検証を続行します。");
            }

            if (cand.EncryptionMode != FtpEncryptionMode.None)
            {
                attemptedEncrypted = true;
                lastEncryptedMethod = cand.Label;
            }

            TResource resource;
            try
            {
                resource = await tryConnectAndLoginAsync(cand, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception connectEx)
            {
                if (cand.EncryptionMode != FtpEncryptionMode.None && IsDefinitiveFtpAuthenticationFailure(connectEx))
                {
                    log?.Invoke($"[自動接続] {cand.Label} で認証拒否 (530) を検出したため安全に中断しました。");
                    throw;
                }
                if (cand.EncryptionMode != FtpEncryptionMode.None)
                {
                    lastEncryptedFailure = connectEx.Message;
                }
                lastEx = connectEx;
                failures.Add($"{cand.Label}: {connectEx.Message}");
                log?.Invoke($"[自動接続] {cand.Label} では接続に失敗したため次候補を試行します: {connectEx.Message}");
                continue;
            }

            try
            {
                await verifyListingAsync(resource, cand, ct);
                log?.Invoke($"[自動接続] 最適な接続方式を確定しました: {cand.Label}");
                return (resource, cand);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (disposeResourceAsync != null)
                {
                    try { await disposeResourceAsync(resource); } catch { }
                }
                throw;
            }
            catch (Exception listEx)
            {
                if (disposeResourceAsync != null)
                {
                    try { await disposeResourceAsync(resource); } catch { }
                }
                if (cand.EncryptionMode != FtpEncryptionMode.None)
                {
                    lastEncryptedFailure = listEx.Message;
                }
                lastEx = listEx;
                failures.Add($"{cand.Label} (一覧検証): {listEx.Message}");
                log?.Invoke($"[自動接続] {cand.Label} はログイン後の一覧取得に失敗しました: {listEx.Message}");
            }
        }

        string detail = failures.Count > 0 ? string.Join(" / ", failures) : "利用可能な接続方式がありません。";
        throw new IOException($"自動接続ですべての方式（FTPS / FTP・データチャネル一覧確認）に失敗しました: {detail}", lastEx);
    }

    internal static async Task<FtpProfile?> ConnectRawFtpClientAsync(
        AsyncFtpClient client,
        FtpConnectionInfo info,
        FtpProfile? cachedProfile,
        CancellationToken ct,
        FtpEncryptionMode? lockedEncryptionMode = null,
        Action<string>? log = null,
        Func<AutoFtpPlaintextFallbackPromptInfo, Task<bool>>? confirmPlaintextFallback = null)
    {
        var (activeClient, profile) = await ConnectRawFtpClientWithFreshAutoAsync(
            client, info, cachedProfile, ct, lockedEncryptionMode, log, confirmPlaintextFallback);
        if (!ReferenceEquals(activeClient, client))
        {
            try { await activeClient.DisposeAsync(); } catch { }
            if (profile != null)
            {
                client.LoadProfile(profile);
                client.Config.DataConnectionType = profile.DataConnection;
                client.Config.RetryAttempts = 0;
                client.Config.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
                client.Config.ValidateAnyCertificate = info.AllowInvalidCert;
                await client.Connect(ct);
            }
        }
        return profile;
    }

    internal static async Task<(AsyncFtpClient Client, FtpProfile? Profile)> ConnectRawFtpClientWithFreshAutoAsync(
        AsyncFtpClient initialClient,
        FtpConnectionInfo info,
        FtpProfile? cachedProfile,
        CancellationToken ct,
        FtpEncryptionMode? lockedEncryptionMode = null,
        Action<string>? log = null,
        Func<AutoFtpPlaintextFallbackPromptInfo, Task<bool>>? confirmPlaintextFallback = null)
    {
        bool requireEncrypted = lockedEncryptionMode is FtpEncryptionMode.Explicit or FtpEncryptionMode.Implicit;

        if (cachedProfile != null)
        {
            try
            {
                initialClient.LoadProfile(cachedProfile);
                initialClient.Config.DataConnectionType = cachedProfile.DataConnection;
                initialClient.Config.RetryAttempts = 0;
                initialClient.Config.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
                initialClient.Config.ValidateAnyCertificate = info.AllowInvalidCert;
                if (requireEncrypted)
                {
                    initialClient.Config.EncryptionMode = lockedEncryptionMode!.Value;
                }
                else if (lockedEncryptionMode == FtpEncryptionMode.None)
                {
                    initialClient.Config.EncryptionMode = FtpEncryptionMode.None;
                }
                await initialClient.Connect(ct);
                if (requireEncrypted && initialClient.Config.EncryptionMode == FtpEncryptionMode.None)
                {
                    throw new IOException("TLS/FTPS セッションからの平文ダウングレードをブロックしました。");
                }
                return (initialClient, cachedProfile);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                if (requireEncrypted || lockedEncryptionMode.HasValue || info.Encryption != EncryptionOption.Auto) throw;
            }
        }

        if (requireEncrypted)
        {
            initialClient.Config.EncryptionMode = lockedEncryptionMode!.Value;
            initialClient.Config.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
            initialClient.Config.ValidateAnyCertificate = info.AllowInvalidCert;
            await initialClient.Connect(ct);
            if (initialClient.Config.EncryptionMode == FtpEncryptionMode.None)
            {
                throw new IOException("TLS/FTPS セッションからの平文ダウングレードをブロックしました。");
            }
            return (initialClient, null);
        }

        if (lockedEncryptionMode == FtpEncryptionMode.None)
        {
            initialClient.Config.EncryptionMode = FtpEncryptionMode.None;
            if (cachedProfile != null)
            {
                initialClient.Config.DataConnectionType = cachedProfile.DataConnection;
            }
            initialClient.Config.RetryAttempts = 0;
            await initialClient.Connect(ct);
            return (initialClient, null);
        }

        if (info.Encryption == EncryptionOption.Auto)
        {
            // P1-01 / P2-01 (v1.1.26): 候補ごとに独立した AsyncFtpClient を生成し、
            // (1) 接続・認証フェーズ と (2) PWD＋GetListing＋完了応答厳格検証フェーズ を分離実行する。
            var candidates = BuildAutoConnectCandidates(info.Port);
            var (winningClient, selected) = await SelectWorkingAutoResourceAsync(
                candidates,
                tryConnectAndLoginAsync: async (cand, token) =>
                {
                    var probeClient = CreateRawFtpClient(info);
                    try
                    {
                        probeClient.Config.EncryptionMode = cand.EncryptionMode;
                        probeClient.Config.DataConnectionType = cand.DataConnectionType;
                        probeClient.Config.RetryAttempts = 0;
                        probeClient.Config.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
                        probeClient.Config.ValidateAnyCertificate = info.AllowInvalidCert;
                        probeClient.Config.ConnectTimeout = 6000;
                        probeClient.Config.ReadTimeout = 8000;
                        probeClient.Config.DataConnectionConnectTimeout = 6000;
                        probeClient.Config.DataConnectionReadTimeout = 8000;

                        await probeClient.Connect(token);
                        return probeClient;
                    }
                    catch
                    {
                        try { await probeClient.DisposeAsync(); } catch { }
                        throw;
                    }
                },
                verifyListingAsync: async (probeClient, _, token) =>
                {
                    string workingDir = "/";
                    try
                    {
                        string pwd = await probeClient.GetWorkingDirectory(token);
                        if (!string.IsNullOrWhiteSpace(pwd)) workingDir = pwd;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception pwdEx) when (IsDefinitiveFtpAuthenticationFailure(pwdEx))
                    {
                        throw;
                    }
                    catch { }

                    // P2-01 (v1.1.26) / P2-02 (v1.4.5): GetListing 実行中に受け取った応答列だけを厳格検査し、
                    // ProFTPD の既存空フォルダ 450 応答は DirectoryExists で実在確認できた場合のみ正常な空一覧として受理する
                    probeClient.LastReplies?.Clear();
                    var items = await probeClient.GetListing(workingDir, FtpListOption.Auto, token) ?? Array.Empty<FtpListItem>();
                    await ValidateAndFinalizeFtpListingOutcomeAsync(
                        workingDir,
                        items,
                        () => ValidateFluentFtpListingClientOutcome(probeClient, items.Length, throwProtocolRejectionOn5xx: true),
                        (dir, tok) => probeClient.DirectoryExists(dir, tok),
                        token);

                    // 完了応答まで確認できたため通常運用タイムアウトへ復元
                    probeClient.Config.ConnectTimeout = 10000;
                    probeClient.Config.ReadTimeout = 30000;
                    probeClient.Config.DataConnectionConnectTimeout = 10000;
                    probeClient.Config.DataConnectionReadTimeout = 30000;
                },
                disposeResourceAsync: async c => { try { await c.DisposeAsync(); } catch { } },
                ct,
                log,
                confirmPlaintextFallback,
                connectionInfoForPrompt: info);

            var profile = new FtpProfile
            {
                Host = info.Host,
                Credentials = winningClient.Credentials,
                Encryption = selected.EncryptionMode,
                Protocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                DataConnection = selected.DataConnectionType,
                Encoding = winningClient.Encoding,
                RetryAttempts = 0
            };
            return (winningClient, profile);
        }

        await initialClient.Connect(ct);
        return (initialClient, null);
    }

    public async Task ConnectAsync(
        FtpConnectionInfo info,
        Action<string> log,
        CancellationToken ct,
        Func<SftpHostKeyPromptInfo, bool>? confirmSftpHostKey = null,
        Func<AutoFtpPlaintextFallbackPromptInfo, Task<bool>>? confirmPlaintextFallback = null,
        FtpBookmark? activeBookmark = null)
    {
        await DisconnectAsync();
        _connInfo = info;
        _negotiatedProfile = null;
        _establishedEncryptionMode = null;
        _activeSessionId = Guid.NewGuid().ToString("N");
        _activeServerContext = ServerProtectionHelper.BuildActiveServerContext(_activeSessionId, info, activeBookmark);
        LastListingHiddenFilesMayBeIncomplete = false;
        LastConnectDeferredAutoRecoveryDueToReadOnly = false;
        LastConnectRecoveryCheckState = new PendingRecoveryBadgeState(PendingRecoveryCheckStatus.Unknown, 0);

        await _browseLock.WaitAsync(ct);
        try
        {
            ConnectionStateChanged?.Invoke("Connecting");
            _browseClient = CreateClient(info);
            _negotiatedProfile = await ConnectClientAsync(_browseClient, info, null, ct, null, confirmSftpHostKey, log, confirmPlaintextFallback);
            _establishedEncryptionMode = _browseClient.EstablishedFtpEncryptionMode;
            ConnectionStateChanged?.Invoke("Connected");
            log($"接続成功: {FormatConnectionDisplay(info)} ({_browseClient.EstablishedProtocolSummary})");
            if (info.Encryption.IsFtpFamily() && _establishedEncryptionMode == FtpEncryptionMode.None)
            {
                log("[セキュリティ注意] 平文 FTP (非暗号化) で接続されています。機密データの転送には FTPS / SFTP を推奨します。");
            }
            else if (info.Encryption == EncryptionOption.WebDavHttp || (info.Encryption.IsS3() && info.S3UseHttp))
            {
                log("[セキュリティ注意] 非暗号化 HTTP で接続されています。機密データの転送には HTTPS を推奨します。");
            }
            else if (info.Encryption.IsSftp() && info.AllowInvalidCert)
            {
                log("[セキュリティ注意] 未知・変更された SSH ホスト鍵の自動許可が有効です。信頼できるサーバーでのみ使用してください。");
            }
            else if (info.AllowInvalidCert)
            {
                log("[セキュリティ注意] 自己署名/未検証TLS証明書の許可が有効です。信頼できるサーバーでのみ使用してください。");
            }
        }
        catch
        {
            _connInfo = null;
            _negotiatedProfile = null;
            _establishedEncryptionMode = null;
            _activeSessionId = "";
            _activeServerContext = null;
            LastListingHiddenFilesMayBeIncomplete = false;
            if (_browseClient != null)
            {
                try { await _browseClient.DisposeAsync(); } catch { }
                _browseClient = null;
            }
            ConnectionStateChanged?.Invoke("Disconnected");
            throw;
        }
        finally
        {
            _browseLock.Release();
        }

        // P1-02 (v1.3.2) / P2-03 (v1.4.5):
        // 読み取り専用モードではサーバーを変更する自動復旧を保留し、復旧ジャーナル取得に失敗した場合も
        // 未処理例外で接続状態や KeepAlive を不整合にせず、読み取り専用接続と安全保護を正しく維持したまま Failed 状態を記録・通知する。
        if (ShouldDeferAutoRecoveryForContext(_activeServerContext))
        {
            var (deferred, recState) = await EvaluateReadOnlyConnectRecoveryDeferralAsync(CheckPendingRecoveryBadgeAsync, log, ct);
            LastConnectDeferredAutoRecoveryDueToReadOnly = deferred;
            LastConnectRecoveryCheckState = recState;
        }
        else
        {
            // P1-02 / P2-16: 前回の異常切断等で残留した安全アップロード復旧ジャーナルがあれば自動復旧・清掃する
            await RecoverPendingJournalEntriesAsync(info, _negotiatedProfile, _establishedEncryptionMode, _activeSessionId, log, ct);
        }

        // 30秒ごとに NOOP を送信して無通信切断を防止（異常時は即再接続を試行）
        _keepAliveCts = new CancellationTokenSource();
        _keepAliveTask = RunKeepAliveLoopAsync(log, _keepAliveCts.Token);
    }

    internal sealed class AutoRecoveryRemoteOps
    {
        public required Func<string, bool, CancellationToken, Task<RemoteFileExistence>> CheckExistsThreeStateAsync { get; init; }
        public required Func<string, CancellationToken, Task<long>> GetVerifiedRemoteSizeAsync { get; init; }
        public required Func<string, CancellationToken, Task> DeleteFileAsync { get; init; }
        public required Func<string, string, CancellationToken, Task> RenameAsync { get; init; }
        public required Func<string, string, bool, CancellationToken, Task> EnsureRemoteFileDeletedStrictAsync { get; init; }
        public Func<UploadJournalEntry, bool>? VerifyLocalBackupIntact { get; init; }
        public Func<UploadJournalEntry, CancellationToken, Task<LocalBackupRecoveryResult>>? TryRecoverLocalBackupFromOldAsync { get; init; }
    }

    /// <summary>
    /// P1-01 (v1.2.7 / v1.2.8): 永続復旧ジャーナルに記録された PC 側自動バックアップの健全性を 3 状態基準で厳密検証する。
    /// ・NotRequired: バックアップ不要のため true。
    /// ・Unknown: 旧形式移行等で要否不明のため false（旧版保全優先）。
    /// ・Required: 実ファイルの存在・読取・サイズ・SHA-256 一致を IsExistingLocalBackupFileIntact で検証。
    /// </summary>
    internal static bool IsJournalLocalBackupIntact(UploadJournalEntry entry)
    {
        if (entry == null) return true;
        if (entry.LocalBackupRequirement == LocalBackupRequirement.NotRequired) return true;
        if (entry.LocalBackupRequirement == LocalBackupRequirement.Unknown) return false;
        if (string.IsNullOrWhiteSpace(entry.LocalBackupPath) || string.IsNullOrWhiteSpace(entry.LocalBackupSha256))
        {
            return false;
        }
        var snap = new BackupFileSnapshot(
            RemotePath: entry.RemotePath,
            RemoteExisted: true,
            RemoteSize: entry.LocalBackupSize,
            RemoteModifiedUtc: DateTime.MinValue,
            BackupLocalPath: entry.LocalBackupPath,
            RelativeBackupPath: "",
            Sha256: entry.LocalBackupSha256,
            RenamedForWindows: false);
        return IsExistingLocalBackupFileIntact(snap);
    }

    /// <summary>
    /// P1-01: 自動復旧の 4 状態（Exists / NotFound / Unknown / DirectoryConflict）厳格判定コア。
    /// 本ファイルまたは退避ファイルに DirectoryConflict（同名ディレクトリ）や Unknown が検出された場合は、
    /// 復元リネーム・削除を一切実行せず ManualReviewRequired へ保護する。
    /// </summary>
    internal static async Task<bool> RecoverSinglePendingUploadCoreAsync(
        UploadJournalEntry entry,
        AutoRecoveryRemoteOps ops,
        Action<string> log,
        CancellationToken ct)
    {
        if (entry.State == UploadJournalState.PathOperationLock)
        {
            UploadRecoveryJournal.RemoveStrict(entry.Id);
            return true;
        }

        // P2-03: 不可逆な削除・復元リネームを開始する前に、関連する全候補（MAIN / OLD / TEMP / CUR / CUR履歴）の状態を一括確認する
        var mainEx = await ops.CheckExistsThreeStateAsync(entry.RemotePath, false, ct);
        var oldEx = string.IsNullOrEmpty(entry.OldRemotePath)
            ? RemoteFileExistence.NotFound
            : await ops.CheckExistsThreeStateAsync(entry.OldRemotePath, true, ct);
        var tmpEx = string.IsNullOrEmpty(entry.TempRemotePath)
            ? RemoteFileExistence.NotFound
            : await ops.CheckExistsThreeStateAsync(entry.TempRemotePath, true, ct);
        var curStagedEx = string.IsNullOrEmpty(entry.StagedCurrentMainRemotePath)
            ? RemoteFileExistence.NotFound
            : await ops.CheckExistsThreeStateAsync(entry.StagedCurrentMainRemotePath, true, ct);

        var historyStates = new List<(string Path, RemoteFileExistence State)>();
        if (entry.StagedCurrentMainHistory != null)
        {
            foreach (string hp in entry.StagedCurrentMainHistory.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal))
            {
                historyStates.Add((hp, await ops.CheckExistsThreeStateAsync(hp, true, ct)));
            }
        }

        bool anyDirectoryConflict =
            mainEx == RemoteFileExistence.DirectoryConflict ||
            oldEx == RemoteFileExistence.DirectoryConflict ||
            tmpEx == RemoteFileExistence.DirectoryConflict ||
            curStagedEx == RemoteFileExistence.DirectoryConflict ||
            historyStates.Any(h => h.State == RemoteFileExistence.DirectoryConflict);

        if (anyDirectoryConflict)
        {
            entry.State = UploadJournalState.ManualReviewRequired;
            entry.Note = $"自動復旧前の全候補確認で通常ファイル以外（ディレクトリ衝突）を検出したため、削除・復元を一切実行せず手動確認待ちとしました (main={mainEx}, old={oldEx}, tmp={tmpEx}, cur={curStagedEx})。";
            UploadRecoveryJournal.UpsertStrict(entry);
            log($"[自動復旧保留・ディレクトリ衝突] {entry.RemotePath}: {entry.Note}");
            return false;
        }

        bool anyUnknown =
            mainEx == RemoteFileExistence.Unknown ||
            oldEx == RemoteFileExistence.Unknown ||
            tmpEx == RemoteFileExistence.Unknown ||
            curStagedEx == RemoteFileExistence.Unknown ||
            historyStates.Any(h => h.State == RemoteFileExistence.Unknown);

        if (anyUnknown)
        {
            log($"[自動復旧保留] 全候補の状態を確定できないため削除・復元を実行せずジャーナルを保持します: {entry.RemotePath} (main={mainEx}, old={oldEx}, tmp={tmpEx}, cur={curStagedEx})");
            return false;
        }

        bool mainStateConfirmed = false;
        bool oldStateResolved = string.IsNullOrEmpty(entry.OldRemotePath);
        bool tempStateResolved = string.IsNullOrEmpty(entry.TempRemotePath);

        if (entry.State == UploadJournalState.ManualRestoreStaging)
        {
            if (mainEx == RemoteFileExistence.NotFound && curStagedEx == RemoteFileExistence.Exists)
            {
                await ops.RenameAsync(entry.StagedCurrentMainRemotePath, entry.RemotePath, ct);
                var verifyMain = await ops.CheckExistsThreeStateAsync(entry.RemotePath, false, ct);
                var verifyCurGone = await ops.CheckExistsThreeStateAsync(entry.StagedCurrentMainRemotePath, true, ct);
                if (verifyMain == RemoteFileExistence.Exists && verifyCurGone == RemoteFileExistence.NotFound)
                {
                    entry.StagedCurrentMainRemotePath = "";
                    entry.State = UploadJournalState.ManualReviewRequired;
                    entry.Note = "中断された手動復元から現在の本ファイルを安全に復元しました。必要に応じて再度手動復旧を選択してください。";
                    UploadRecoveryJournal.UpsertStrict(entry);
                    log($"[自動復旧] 手動復元中断時に退避されていた本ファイルを戻しました（手動確認待ち継続）: {entry.RemotePath}");
                }
            }
            else
            {
                entry.State = UploadJournalState.ManualReviewRequired;
                entry.Note = $"ManualRestoreStaging 状態の自動判定ができないため保護しました (main={mainEx}, old={oldEx}, tmp={tmpEx}, stagedCur={curStagedEx})。";
                UploadRecoveryJournal.UpsertStrict(entry);
            }
            return false;
        }

        if (entry.State == UploadJournalState.DirectSwapPending)
        {
            if (tmpEx == RemoteFileExistence.Exists && mainEx == RemoteFileExistence.Exists)
            {
                // P1-02 (v0.9.2): S3 の疑似リネーム(Copy+Delete)は TEMP と MAIN が同時に存在しても
                // MAIN へのコピーが既に完了しているか未完了かを自動断定できないため、手動確認待ちとして保護する。
                if (UploadRecoveryJournal.ResolveEntryResourceKey(entry).StartsWith("s3:", StringComparison.Ordinal))
                {
                    entry.State = UploadJournalState.ManualReviewRequired;
                    entry.Note = "S3 の直接切替(コピー＋削除)途中で中断された可能性があり、本ファイルと一時ファイルの双方が存在するため手動確認待ちとして保護しました。";
                    UploadRecoveryJournal.UpsertStrict(entry);
                    log($"[自動復旧保留・要確認] {entry.RemotePath}: {entry.Note}");
                    return false;
                }
                await ops.EnsureRemoteFileDeletedStrictAsync(entry.TempRemotePath, "一時ファイル", true, ct);
                UploadRecoveryJournal.RemoveStrict(entry.Id);
                log($"[自動復旧完了] 本ファイル残存を確認のうえ未切替の一時ファイルを回収しました: {entry.TempRemotePath}");
                return true;
            }
            if (tmpEx == RemoteFileExistence.NotFound && mainEx == RemoteFileExistence.Exists)
            {
                long mainSz = await ops.GetVerifiedRemoteSizeAsync(entry.RemotePath, ct);
                if (entry.ExpectedNewSize >= 0 && mainSz == entry.ExpectedNewSize)
                {
                    UploadRecoveryJournal.RemoveStrict(entry.Id);
                    log($"[自動復旧完了] 直接リネーム完了をサイズ整合確認しました: {entry.RemotePath}");
                    return true;
                }
            }

            entry.State = UploadJournalState.ManualReviewRequired;
            entry.Note = $"DirectSwapPending 状態が確定できないため保護しました (main={mainEx}, tmp={tmpEx})。";
            UploadRecoveryJournal.UpsertStrict(entry);
            log($"[自動復旧保留・要確認] {entry.RemotePath}: {entry.Note}");
            return false;
        }

        // 手動復旧の退避カレント(.ftpdxcur)が記録されている場合は、いかなる自動削除も実行する前に手動確認待ちへ保護する
        if (!string.IsNullOrEmpty(entry.StagedCurrentMainRemotePath) ||
            (entry.StagedCurrentMainHistory != null && entry.StagedCurrentMainHistory.Count > 0))
        {
            entry.State = UploadJournalState.ManualReviewRequired;
            entry.Note = "手動復旧時の退避ファイル(.ftpdxcur)が記録されているため、手動確認待ちとして保護しました。";
            UploadRecoveryJournal.UpsertStrict(entry);
            log($"[自動復旧保留・要確認] {entry.RemotePath}: {entry.Note}");
            return false;
        }

        // 退避ファイル (.ftpdxold) と本ファイルの復旧判定（全候補事前検証済み）
        if (!oldStateResolved)
        {
            if (entry.State is UploadJournalState.Swapped or UploadJournalState.OldCleanupPending)
            {
                if (mainEx == RemoteFileExistence.Exists)
                {
                    long mainSz = await ops.GetVerifiedRemoteSizeAsync(entry.RemotePath, ct);
                    if (entry.ExpectedNewSize < 0 || mainSz < 0 || mainSz != entry.ExpectedNewSize)
                    {
                        entry.State = UploadJournalState.ManualReviewRequired;
                        entry.Note = $"切替済み記録ですが本ファイルサイズ整合を確定できないため旧ファイルを自動削除せず保護しました (実サイズ={mainSz}, 期待値={entry.ExpectedNewSize})。";
                        UploadRecoveryJournal.UpsertStrict(entry);
                        log($"[自動復旧保留・要確認] {entry.RemotePath}: {entry.Note}");
                        return false;
                    }

                    mainStateConfirmed = true;
                    bool CheckRecoveryLocalBackupIntact()
                        => entry.LocalBackupRequirement == LocalBackupRequirement.NotRequired ||
                           (ops.VerifyLocalBackupIntact != null
                               ? ops.VerifyLocalBackupIntact(entry)
                               : IsJournalLocalBackupIntact(entry));

                    if (oldEx == RemoteFileExistence.Exists)
                    {
                        bool isInternalOldTemp = IsManagedInternalOldTempPath(entry.RemotePath, entry.OldRemotePath);

                        // P1-01 (v1.2.8): 旧形式からの移行等でバックアップ要否が Unknown の場合は、
                        // 「不要」と断定せず旧版保全を最優先して手動確認待ちへ保護する。
                        if (entry.LocalBackupRequirement == LocalBackupRequirement.Unknown)
                        {
                            entry.State = UploadJournalState.ManualReviewRequired;
                            entry.Note = isInternalOldTemp
                                ? $"旧形式からの移行等により PC 側バックアップ要否を確定できないため、サーバー上の旧退避ファイル ({entry.OldRemotePath}) を削除せず保護しました。「コマンド → 復旧保留の確認・解決...」から確認・保存してください。"
                                : $"サーバー側旧ファイル ({entry.OldRemotePath}) は保持されていますが、PC 側バックアップ要否を確定できないため手動確認待ちとしました。";
                            UploadRecoveryJournal.UpsertStrict(entry);
                            log($"[自動復旧保留・要否不明保護] {entry.RemotePath}: {entry.Note}");
                            return false;
                        }

                        // P1-01 / P1-02 (v1.2.7 / v1.2.8): PC 側バックアップ必須 (Required) の場合は、
                        // 元の期待 SHA-256 と完全一致する復元 (MatchedOriginal) を確認できた場合のみ旧退避ファイルの削除を許可する。
                        // 別版 (PreservedDifferentVersion) または失敗 (Failed) は元の期待ハッシュを保持したままサーバー旧版を保護する。
                        if (entry.LocalBackupRequirement == LocalBackupRequirement.Required && !CheckRecoveryLocalBackupIntact())
                        {
                            LocalBackupRecoveryResult recoverRes = new(LocalBackupRecoveryStatus.Failed);
                            if (ops.TryRecoverLocalBackupFromOldAsync != null)
                            {
                                try
                                {
                                    recoverRes = await ops.TryRecoverLocalBackupFromOldAsync(entry, ct);
                                }
                                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                                {
                                    throw;
                                }
                                catch (Exception rbEx)
                                {
                                    log($"[自動復旧・PCバックアップ再取得失敗] {entry.RemotePath}: {rbEx.Message}");
                                    recoverRes = new(LocalBackupRecoveryStatus.Failed, Detail: rbEx.Message);
                                }
                            }

                            bool matchedAndIntact =
                                recoverRes.Status == LocalBackupRecoveryStatus.MatchedOriginal &&
                                CheckRecoveryLocalBackupIntact();

                            if (!matchedAndIntact)
                            {
                                entry.State = UploadJournalState.ManualReviewRequired;
                                if (recoverRes.Status == LocalBackupRecoveryStatus.PreservedDifferentVersion)
                                {
                                    entry.Note =
                                        $"サーバー旧版 ({entry.OldRemotePath}) を別名 ({recoverRes.PreservedLocalPath}) へ保全しましたが、" +
                                        $"元の期待 SHA-256 と一致しなかったため正常復元とみなさず、サーバー上の旧版 ({entry.OldRemotePath}) も削除せず保護しました。" +
                                        "「コマンド → 復旧保留の確認・解決...」から内容を確認してください。";
                                }
                                else
                                {
                                    entry.Note = isInternalOldTemp
                                        ? $"自動復旧時に PC 側バックアップの健全性（ファイル存在・SHA-256 一致）を確認できなかったため、サーバー上の旧退避ファイル ({entry.OldRemotePath}) を削除せず保護しました。「コマンド → 復旧保留の確認・解決...」から確認・保存してください。"
                                        : $"サーバー側旧ファイル ({entry.OldRemotePath}) は保持されていますが、自動復旧時に PC 側バックアップの健全性を確認できなかったため手動確認待ちとしました。";
                                }
                                UploadRecoveryJournal.UpsertStrict(entry);
                                log($"[自動復旧保留・旧版保護] {entry.RemotePath}: {entry.Note}");
                                return false;
                            }
                        }

                        if (isInternalOldTemp)
                        {
                            try
                            {
                                // P2-05 / P1-01: 厳格削除関数(事前存在・種類確認＋削除直前ローカルバックアップ再検証＋削除後確認)を共通利用
                                await ops.EnsureRemoteFileDeletedStrictAsync(entry.OldRemotePath, "旧退避ファイル", true, ct);
                                oldStateResolved = true;
                                log($"[自動復旧完了] 切替済みアップロードの旧退避ファイルを清掃しました: {entry.OldRemotePath}");
                            }
                            catch (PreDeleteBackupGuardFailedException)
                            {
                                entry.State = UploadJournalState.ManualReviewRequired;
                                entry.Note = $"自動復旧の旧退避ファイル削除直前に PC 側バックアップの消失・改変を検知したため、サーバー上の旧退避ファイル ({entry.OldRemotePath}) を削除せず保護しました。";
                                UploadRecoveryJournal.UpsertStrict(entry);
                                log($"[自動復旧保留・削除直前保護] {entry.RemotePath}: {entry.Note}");
                                return false;
                            }
                        }
                        else
                        {
                            // v0.8.0: サーバー側旧ファイル自動保存（改名またはごみ箱移動）のアーカイブファイルは自動削除せず保護する
                            oldStateResolved = true;
                            log($"[自動復旧完了] 切替済みアップロードのサーバー側旧ファイル保存を確認し保持しました: {entry.OldRemotePath}");
                        }
                    }
                    else
                    {
                        if (entry.LocalBackupRequirement == LocalBackupRequirement.Required && !CheckRecoveryLocalBackupIntact())
                        {
                            entry.State = UploadJournalState.ManualReviewRequired;
                            entry.Note = "切替済みですが、サーバー上に旧退避ファイルが残っておらず PC 側バックアップの健全性（存在・SHA-256 一致）も確認できなかったため手動確認待ちとして通知しました。";
                            UploadRecoveryJournal.UpsertStrict(entry);
                            log($"[自動復旧保留・バックアップ要確認] {entry.RemotePath}: {entry.Note}");
                            return false;
                        }
                        if (entry.LocalBackupRequirement == LocalBackupRequirement.Unknown && entry.OriginalSize >= 0)
                        {
                            entry.State = UploadJournalState.ManualReviewRequired;
                            entry.Note = "旧形式からの移行エントリ（既存ファイルあり）でサーバー上に旧退避ファイルが残っておらず、PC 側バックアップ要否を確認できないため手動確認待ちとして保護しました。";
                            UploadRecoveryJournal.UpsertStrict(entry);
                            log($"[自動復旧保留・要否不明通知] {entry.RemotePath}: {entry.Note}");
                            return false;
                        }
                        oldStateResolved = true;
                    }
                }
                else if (oldEx == RemoteFileExistence.Exists && mainEx == RemoteFileExistence.NotFound)
                {
                    await ops.RenameAsync(entry.OldRemotePath, entry.RemotePath, ct);
                    var verifyMain = await ops.CheckExistsThreeStateAsync(entry.RemotePath, false, ct);
                    var verifyOld = await ops.CheckExistsThreeStateAsync(entry.OldRemotePath, true, ct);
                    mainStateConfirmed = verifyMain == RemoteFileExistence.Exists;
                    oldStateResolved = verifyOld == RemoteFileExistence.NotFound;
                    if (mainStateConfirmed && oldStateResolved)
                    {
                        log($"[自動復旧完了] 退避ファイルから既存ファイルを復元しました: {entry.RemotePath}");
                    }
                }
                else
                {
                    // Swapped / OldCleanupPending で本ファイル・旧退避ファイルがともに不在の場合は自動解決せず手動確認待ちへ保護
                    entry.State = UploadJournalState.ManualReviewRequired;
                    entry.Note = $"切替済み記録({entry.State})ですが本ファイルおよび退避ファイル(.ftpdxold)がいずれも見当たらないため、手動確認待ちとして保護しました。";
                    UploadRecoveryJournal.UpsertStrict(entry);
                    log($"[自動復旧保留・要確認] {entry.RemotePath}: {entry.Note}");
                    return false;
                }
            }
            else if (oldEx == RemoteFileExistence.Exists && mainEx == RemoteFileExistence.NotFound)
            {
                await ops.RenameAsync(entry.OldRemotePath, entry.RemotePath, ct);
                var verifyMain = await ops.CheckExistsThreeStateAsync(entry.RemotePath, false, ct);
                var verifyOld = await ops.CheckExistsThreeStateAsync(entry.OldRemotePath, true, ct);
                mainStateConfirmed = verifyMain == RemoteFileExistence.Exists;
                oldStateResolved = verifyOld == RemoteFileExistence.NotFound;
                if (mainStateConfirmed && oldStateResolved)
                {
                    log($"[自動復旧完了] 中断時に退避されていた既存ファイルを復元しました: {entry.RemotePath}");
                }
            }
            else if (oldEx == RemoteFileExistence.Exists && mainEx == RemoteFileExistence.Exists)
            {
                entry.State = UploadJournalState.ManualReviewRequired;
                entry.Note = "本ファイルと退避ファイル(.ftpdxold)の両方が存在するため手動確認待ちとして保護しました。";
                UploadRecoveryJournal.UpsertStrict(entry);
                log($"[自動復旧保留・要確認] 本ファイルと退避ファイルの両方が存在します: {entry.RemotePath} / {entry.OldRemotePath}");
                return false;
            }
            else if (oldEx == RemoteFileExistence.NotFound)
            {
                if (entry.State is UploadJournalState.TempUploadPending or UploadJournalState.TempPendingCleanup or UploadJournalState.TempUploaded or UploadJournalState.OldStagedPending)
                {
                    oldStateResolved = true;
                }
                else
                {
                    entry.State = UploadJournalState.ManualReviewRequired;
                    entry.Note = $"退避ファイルが見当たらない状態({entry.State})のため自動削除せず手動確認待ちとしました。";
                    UploadRecoveryJournal.UpsertStrict(entry);
                    log($"[自動復旧保留・要確認] {entry.RemotePath}: {entry.Note}");
                    return false;
                }
            }
        }

        if (!mainStateConfirmed || !tempStateResolved)
        {
            var mainCheck = mainStateConfirmed
                ? RemoteFileExistence.Exists
                : await ops.CheckExistsThreeStateAsync(entry.RemotePath, false, ct);
            if (mainCheck == RemoteFileExistence.DirectoryConflict)
            {
                entry.State = UploadJournalState.ManualReviewRequired;
                entry.Note = $"本ファイルパスに同名ディレクトリが存在するため一時ファイルを自動削除せず手動確認待ちとしました: {entry.RemotePath}";
                UploadRecoveryJournal.UpsertStrict(entry);
                log($"[自動復旧保留・ディレクトリ衝突] {entry.RemotePath}: {entry.Note}");
                return false;
            }
            if (mainCheck == RemoteFileExistence.Unknown)
            {
                log($"[自動復旧保留] 本ファイルの存在確認が不確定のため一時ファイルを削除せず保持します: {entry.RemotePath}");
                return false;
            }

            if (mainCheck == RemoteFileExistence.Exists)
            {
                mainStateConfirmed = true;
                if (tmpEx == RemoteFileExistence.Exists)
                {
                    await ops.EnsureRemoteFileDeletedStrictAsync(entry.TempRemotePath, "一時ファイル", true, ct);
                    tempStateResolved = true;
                    log($"[一時ファイル回収] 本ファイル存在を確認のうえ残留一時ファイルを削除しました: {entry.TempRemotePath}");
                }
                else
                {
                    tempStateResolved = true;
                }
            }
            else
            {
                if (tmpEx == RemoteFileExistence.NotFound)
                {
                    mainStateConfirmed = true;
                    tempStateResolved = true;
                }
                else
                {
                    long tmpSz = await ops.GetVerifiedRemoteSizeAsync(entry.TempRemotePath, ct);
                    bool provablyIncompletePartial =
                        entry.State is UploadJournalState.TempUploadPending or UploadJournalState.TempPendingCleanup &&
                        entry.ExpectedNewSize >= 0 &&
                        tmpSz >= 0 &&
                        tmpSz != entry.ExpectedNewSize;

                    if (provablyIncompletePartial)
                    {
                        await ops.EnsureRemoteFileDeletedStrictAsync(entry.TempRemotePath, "未完了の一時ファイル", true, ct);
                        mainStateConfirmed = true;
                        tempStateResolved = true;
                        log($"[一時ファイル回収] 不完全な途中一時ファイル({tmpSz}/{entry.ExpectedNewSize} bytes)を削除しました: {entry.TempRemotePath}");
                    }
                    else
                    {
                        entry.State = UploadJournalState.ManualReviewRequired;
                        entry.Note = $"本ファイル・旧ファイルが不在で一時ファイルのみ残存しているため自動削除せず保護しました (size={tmpSz}, expected={entry.ExpectedNewSize})。";
                        UploadRecoveryJournal.UpsertStrict(entry);
                        log($"[自動復旧保留・要確認] {entry.RemotePath}: {entry.Note}");
                        return false;
                    }
                }
            }
        }

        if (mainStateConfirmed && oldStateResolved && tempStateResolved)
        {
            UploadRecoveryJournal.RemoveStrict(entry.Id);
            return true;
        }
        log($"[自動復旧保留] すべての復旧条件が確定していないためジャーナルを保持します: {entry.RemotePath}");
        return false;
    }

    /// <summary>
    /// P1-01 (v1.2.7): 異常終了後の自動復旧で PC 側バックアップが消失・改変されていた場合、
    /// サーバー上に残っている旧退避ファイル (entry.OldRemotePath) から元の保存先フォルダへ再取得・SHA-256 検証・ジャーナル更新を行う。
    /// 保存先ディレクトリが不明・リパースポイント検出・サイズ不一致等の場合は一切上書きせず false を返し、
    /// 呼び出し元でサーバー上の旧版を ManualReviewRequired として保護する。
    /// </summary>
    /// <summary>
    /// P2-01 (v1.2.10): 指定の JsonObject が FTPDX の管理用バックアップマニフェストであり、
    /// かつ現在の接続先 (host / port / user / encryption) のスナップショットへ正当に帰属していることを厳密検証する。
    /// 利用者の Web サイトに含まれる PWA 用 manifest.json 等や別サーバー／別アカウントのマニフェストを明確に拒否する。
    /// </summary>
    internal static bool IsAuthenticFtpdxBackupManifestObject(
        JsonObject? rootObj,
        FtpConnectionInfo info,
        out string rejectReason)
    {
        rejectReason = "";
        if (rootObj == null)
        {
            rejectReason = "JSON オブジェクトではありません";
            return false;
        }

        int schemaVer = -1;
        if (rootObj["schemaVersion"] is not JsonValue sv || !sv.TryGetValue(out schemaVer) || schemaVer < 1)
        {
            rejectReason = "FTPDX バックアップマニフェストの schemaVersion が存在しません（利用者ファイル等の可能性があります）";
            return false;
        }

        if (rootObj["entries"] is not JsonArray)
        {
            rejectReason = "FTPDX バックアップマニフェストの entries 配列が存在しません";
            return false;
        }

        if (schemaVer >= 2)
        {
            string? filesSub = rootObj["filesSubdirectory"] is JsonValue fsVal && fsVal.TryGetValue(out string? fsStr) ? fsStr : null;
            if (!string.Equals(filesSub, "files", StringComparison.Ordinal))
            {
                rejectReason = $"FTPDX 管理用マニフェストの filesSubdirectory が期待値 (files) と一致しません (実値={filesSub ?? "(null)"})";
                return false;
            }
        }

        string? mHost = rootObj["host"] is JsonValue hVal && hVal.TryGetValue(out string? hStr) ? hStr : null;
        if (string.IsNullOrWhiteSpace(mHost) || !string.Equals(mHost.Trim(), (info.Host ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
        {
            rejectReason = $"マニフェストの接続先ホスト ({mHost ?? "(なし)"}) が現在の接続先 ({info.Host}) と一致しません";
            return false;
        }

        if (rootObj["port"] is not JsonValue pVal || !pVal.TryGetValue(out int mPort) || mPort != info.Port)
        {
            rejectReason = $"マニフェストのポート番号が現在の接続先 ({info.Port}) と一致しません";
            return false;
        }

        string? mUser = rootObj["user"] is JsonValue uVal && uVal.TryGetValue(out string? uStr) ? uStr : null;
        if (mUser == null || !string.Equals(mUser, info.User ?? "", StringComparison.Ordinal))
        {
            rejectReason = $"マニフェストのユーザー名 ({mUser ?? "(なし)"}) が現在の接続先 ({info.User}) と一致しません";
            return false;
        }

        string? mEnc = rootObj["encryption"] is JsonValue eVal && eVal.TryGetValue(out string? eStr) ? eStr : null;
        if (!string.IsNullOrWhiteSpace(mEnc) &&
            !string.Equals(mEnc.Trim(), info.Encryption.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            rejectReason = $"マニフェストの接続方式 ({mEnc}) が現在の接続先 ({info.Encryption}) と一致しません";
            return false;
        }

        return true;
    }

    internal static TimeSpan? BackupManifestLockTimeoutOverrideForTest { get; set; }

    /// <summary>
    /// P2-01 (v1.2.11): スナップショットディレクトリ単位のクロスプロセス＆クロススレッド排他ロック識別子を算出する。
    /// ・ロックファイル自体は AppData（テスト時は JournalDirectoryOverride）配下に配置し、バックアップフォルダを汚さない。
    /// </summary>
    internal static (string LockName, string LockDirectory) BuildBackupManifestLockIdentity(string snapshotDir)
    {
        string fullSnap = Path.GetFullPath(snapshotDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string canonicalKey = OperatingSystem.IsWindows() ? fullSnap.ToLowerInvariant() : fullSnap;
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalKey))).ToLowerInvariant()[..16];
        string lockName = $"Local\\FTPDX.BackupManifest.{hash}";
        string lockDir = !string.IsNullOrWhiteSpace(UploadRecoveryJournal.JournalDirectoryOverride)
            ? UploadRecoveryJournal.JournalDirectoryOverride!
            : PlatformServices.AppDataPaths.GetAppDataDirectory();
        return (lockName, lockDir);
    }

    /// <summary>
    /// P2-01 (v1.2.11): 同一スナップショットの manifest.json に対する読込・更新・原子的置換・再検証を一体の排他区間で直列化する。
    /// 通常アップロード (WriteBackupManifestStrict) と複数スレッド／複数プロセスによる自動復旧 (UpdateBackupManifestAfterAutoRecoveryStrict) の
    /// 双方が共通ロックを使用するため、並行更新時のロストアップデートを構造的に防止する。
    /// </summary>
    internal static T ExecuteWithBackupManifestLock<T>(
        string snapshotDir,
        Func<T> action,
        TimeSpan? timeoutOverride = null,
        CancellationToken ct = default)
    {
        var (lockName, lockDir) = BuildBackupManifestLockIdentity(snapshotDir);
        TimeSpan effectiveTimeout = timeoutOverride ?? BackupManifestLockTimeoutOverrideForTest ?? TimeSpan.FromSeconds(15);
        string timeoutMsg = $"バックアップマニフェスト ({snapshotDir}) の排他ロックを {effectiveTimeout.TotalSeconds:0.#} 秒以内に取得できませんでした。";

        if (!ct.CanBeCanceled)
        {
            return PlatformServices.CrossProcessLock.ExecuteWithLock(
                lockName,
                lockDir,
                effectiveTimeout,
                timeoutMsg,
                action);
        }

        // P2-02 (v1.2.15): 排他ロック待機中も最大 50ms 刻みで CancellationToken を監視し、
        // キャンセル指示時に最大 15 秒待機せず即座に OperationCanceledException で中断する。
        ct.ThrowIfCancellationRequested();
        var sw = Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            TimeSpan remaining = effectiveTimeout - sw.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                throw new TimeoutException(timeoutMsg);
            }

            TimeSpan slice = remaining < TimeSpan.FromMilliseconds(50)
                ? remaining
                : TimeSpan.FromMilliseconds(50);

            IDisposable? handle = PlatformServices.CrossProcessLock.TryAcquireHandle(lockName, lockDir, slice);
            if (handle != null)
            {
                using (handle)
                {
                    ct.ThrowIfCancellationRequested();
                    return action();
                }
            }
        }
    }

    private static bool TryLoadAuthenticFtpdxManifestObject(string manifestPath, FtpConnectionInfo info, out JsonObject? parsedObj)
    {
        parsedObj = null;
        if (!File.Exists(manifestPath)) return false;
        try
        {
            var parsed = JsonNode.Parse(File.ReadAllText(manifestPath, Encoding.UTF8)) as JsonObject;
            if (IsAuthenticFtpdxBackupManifestObject(parsed, info, out _))
            {
                parsedObj = parsed;
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static bool ManifestContainsRemotePath(JsonObject manifestObj, string canonicalRemote, string virtualRemote)
    {
        if (manifestObj["entries"] is not JsonArray arr) return false;
        foreach (var node in arr)
        {
            if (node is JsonObject obj)
            {
                string rp = obj["remotePath"]?.GetValue<string>() ?? "";
                if (string.Equals(rp, canonicalRemote, StringComparison.Ordinal) ||
                    string.Equals(rp, virtualRemote, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// P2-02 (v1.2.9) / P2-01 (v1.2.10) / P2-02 (v1.2.11): PC 側バックアップファイルの管理用スナップショットディレクトリと manifest.json を特定する。
    /// 1) 復旧ジャーナルに記録済みの LocalBackupSnapshotDir / LocalBackupManifestPath を最優先で使用し、推測に依存しない。
    /// 2) ジャーナルに未記録の旧形式エントリでは、固定 16 階層の上限を撤廃してファイルシステムルートまで循環検知付きで全階層を走査し、
    ///    実在かつ接続先帰属が一致する正当な FTPDX 管理用 manifest.json のみを確定採用する。
    /// 3) 正当な管理用 manifest.json を確定できない（存在しない・破損している・複数候補で曖昧）場合は、
    ///    不確実な推測による別フォルダへの新規作成を一切行わず例外送出してサーバー上の旧版を保護する（フェイルクローズ）。
    /// </summary>
    internal static (string SnapshotDir, string ManifestPath) ResolveBackupManifestLocationForRecovery(
        UploadJournalEntry entry,
        FtpConnectionInfo info,
        string localBackupPath)
    {
        string fullBackupPath = Path.GetFullPath(localBackupPath);
        string backupDir = Path.GetDirectoryName(fullBackupPath) ?? "";
        if (string.IsNullOrWhiteSpace(backupDir))
        {
            throw new IOException($"バックアップ保存先フォルダを特定できません: {localBackupPath}");
        }

        var pathCmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        // 1) 最優先: ジャーナルに確定記録されたスナップショットディレクトリ／マニフェストパスを使用
        if (!string.IsNullOrWhiteSpace(entry.LocalBackupSnapshotDir) || !string.IsNullOrWhiteSpace(entry.LocalBackupManifestPath))
        {
            string snapDir = !string.IsNullOrWhiteSpace(entry.LocalBackupSnapshotDir)
                ? Path.GetFullPath(entry.LocalBackupSnapshotDir)
                : Path.GetDirectoryName(Path.GetFullPath(entry.LocalBackupManifestPath)) ?? "";
            if (string.IsNullOrWhiteSpace(snapDir))
            {
                throw new IOException($"ジャーナル記録のバックアップスナップショット先が無効です: {entry.LocalBackupSnapshotDir}");
            }

            string expectedManifest = Path.GetFullPath(Path.Combine(snapDir, "manifest.json"));
            string recordedManifest = !string.IsNullOrWhiteSpace(entry.LocalBackupManifestPath)
                ? Path.GetFullPath(entry.LocalBackupManifestPath)
                : expectedManifest;

            if (!string.Equals(recordedManifest, expectedManifest, pathCmp))
            {
                throw new IOException($"ジャーナル記録の manifest.json パス ({recordedManifest}) がスナップショット直下 ({expectedManifest}) と一致しません。");
            }
            if (!IsPathUnderDirectory(fullBackupPath, snapDir) || string.Equals(fullBackupPath, expectedManifest, pathCmp))
            {
                throw new IOException($"バックアップファイル ({fullBackupPath}) が記録済みスナップショットディレクトリ ({snapDir}) 配下に属していないため更新を中止しました。");
            }
            return (snapDir, expectedManifest);
        }

        // 2) 旧形式エントリ向けフォールバック（階層上限なし・循環検知付きでファイルシステムルートまで走査）:
        //    実ファイル格納先 (files/ 配下) の利用者 manifest.json (PWA 用等) と誤認しないよう、
        //    上位の "files" 境界の親ディレクトリ群をすべて収集し、実在かつ正当な FTPDX 管理用 manifest.json のみを候補とする。
        var filesAncestors = new List<string>();
        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var visitedDirs = new HashSet<string>(pathComparer);
        string? cur = backupDir;
        while (!string.IsNullOrEmpty(cur) && visitedDirs.Add(cur))
        {
            if (string.Equals(Path.GetFileName(cur), "files", StringComparison.OrdinalIgnoreCase))
            {
                string? parentOfFiles = Path.GetDirectoryName(cur);
                if (!string.IsNullOrWhiteSpace(parentOfFiles))
                {
                    filesAncestors.Add(parentOfFiles);
                }
            }
            string? parent = Path.GetDirectoryName(cur);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, cur, pathCmp))
            {
                break;
            }
            cur = parent;
        }

        string canonicalRemote = entry.RemotePath;
        string virtualRemote = TryToVirtualRemotePath(info, entry.RemotePath, out var vPath) ? vPath : entry.RemotePath;

        var authenticCandidates = new List<(string SnapDir, string ManifestPath, bool MatchesRemoteEntry)>();
        for (int i = filesAncestors.Count - 1; i >= 0; i--)
        {
            string snapCand = filesAncestors[i];
            string manifestCand = Path.Combine(snapCand, "manifest.json");
            if (TryLoadAuthenticFtpdxManifestObject(manifestCand, info, out var parsedManifest) && parsedManifest != null)
            {
                bool matchesRemote = ManifestContainsRemotePath(parsedManifest, canonicalRemote, virtualRemote);
                authenticCandidates.Add((snapCand, manifestCand, matchesRemote));
            }
        }

        // files 境界が見つからないフラット構成でも、backupDir 直下に正当な既存 FTPDX 管理用 manifest.json が実在する場合のみ採用
        if (authenticCandidates.Count == 0 && filesAncestors.Count == 0)
        {
            string flatManifest = Path.Combine(backupDir, "manifest.json");
            if (!string.Equals(fullBackupPath, Path.GetFullPath(flatManifest), pathCmp) &&
                TryLoadAuthenticFtpdxManifestObject(flatManifest, info, out var parsedFlat) &&
                parsedFlat != null)
            {
                bool matchesRemote = ManifestContainsRemotePath(parsedFlat, canonicalRemote, virtualRemote);
                authenticCandidates.Add((backupDir, flatManifest, matchesRemote));
            }
        }

        if (authenticCandidates.Count == 1)
        {
            return (authenticCandidates[0].SnapDir, authenticCandidates[0].ManifestPath);
        }

        if (authenticCandidates.Count > 1)
        {
            var exactRemoteMatches = authenticCandidates.Where(c => c.MatchesRemoteEntry).ToList();
            if (exactRemoteMatches.Count == 1)
            {
                return (exactRemoteMatches[0].SnapDir, exactRemoteMatches[0].ManifestPath);
            }
            throw new IOException($"旧形式バックアップファイル ({fullBackupPath}) の上位に複数の正当な FTPDX manifest.json が存在し帰属先を一意に特定できないため、安全のため自動復旧を保留しました。");
        }

        // P2-02 (v1.2.11): 正当なスナップショット管理用 manifest.json を確定できない場合は、
        // 不確実な推測による別フォルダへの新規作成を一切行わず例外送出してサーバー旧版を保護する。
        throw new IOException($"旧形式の復旧エントリ ({entry.RemotePath}) に対応する正当な FTPDX 管理用 manifest.json を特定できなかったため、推測による新規作成を行わずサーバー上の旧版を保護しました: {fullBackupPath}");
    }

    /// <summary>
    /// P2-02 (v1.2.9) / P2-01 (v1.2.10) / P2-01 (v1.2.11): 自動復旧で PC 側バックアップを再取得・SHA-256 検証した直後に、
    /// スナップショット単位のクロスプロセス排他ロック下で管理用 manifest.json の正当性・帰属を検証し、
    /// 参照先 (relativeBackupPath)・サイズ・SHA-256 を読込→更新→原子的置換→再照合まで一体実行する。
    /// 利用者の Web サイト用 manifest.json や別スナップショットのマニフェストは絶対に書き換えず、失敗時は例外送出してサーバー旧版を保護する。
    /// </summary>
    /// <summary>
    /// P2-01 (v1.2.12): 通常アップロード (WriteBackupManifestStrict) と自動復旧 (UpdateBackupManifestAfterAutoRecoveryStrict) の
    /// 双方が共通利用する、スナップショット単位のクロスプロセス排他ロック付き manifest.json 統合更新エンジン。
    /// ・排他ロック内で「最新 manifest.json の読込 → 帰属・正当性検証 → 差分マージ → 一時ファイル原子置換 → 再読込検証」を一貫実行し、
    ///   通常転送と自動復旧が同一スナップショットへ並行書き込みしても更新内容の消失 (ロストアップデート) を構造的に防止する。
    /// </summary>
    private static void MutateBackupManifestLockedStrict(
        string snapshotDir,
        string manifestPath,
        FtpConnectionInfo connInfo,
        string siteLabel,
        string remoteBaseDir,
        Action<JsonObject, JsonArray, string> mutateManifest,
        Func<JsonArray, bool> verifyPersistedEntries,
        Action? validateInsideLock = null)
    {
        ExecuteWithBackupManifestLock(snapshotDir, () =>
        {
            Directory.CreateDirectory(snapshotDir);
            ValidateNoReparsePointFromRoot(snapshotDir);
            validateInsideLock?.Invoke();

            if (Directory.Exists(manifestPath))
            {
                throw new IOException($"manifest.json のパスに同名ディレクトリが存在するため更新できません: {manifestPath}");
            }
            if (File.Exists(manifestPath))
            {
                ValidateNoReparsePointInPathHierarchy(snapshotDir, manifestPath);
            }

            string nowUtc = DateTime.UtcNow.ToString("O");
            JsonObject rootObj;
            JsonArray entriesArr;

            if (File.Exists(manifestPath))
            {
                string existingJson = File.ReadAllText(manifestPath, Encoding.UTF8);
                var parsed = JsonNode.Parse(existingJson) as JsonObject;
                if (!IsAuthenticFtpdxBackupManifestObject(parsed, connInfo, out string rejectReason))
                {
                    throw new IOException($"管理用バックアップマニフェスト (manifest.json) の正当性または帰属検証に失敗したため更新を中止しました ({rejectReason}): {manifestPath}");
                }
                rootObj = parsed!;
                entriesArr = (JsonArray)rootObj["entries"]!;
            }
            else
            {
                entriesArr = new JsonArray();
                rootObj = new JsonObject
                {
                    ["schemaVersion"] = 2,
                    ["createdAtUtc"] = nowUtc,
                    ["host"] = connInfo.Host,
                    ["port"] = connInfo.Port,
                    ["user"] = connInfo.User,
                    ["encryption"] = connInfo.Encryption.ToString(),
                    ["siteLabel"] = string.IsNullOrWhiteSpace(siteLabel) ? connInfo.Host : siteLabel,
                    ["remoteBaseDir"] = string.IsNullOrWhiteSpace(remoteBaseDir) ? "/" : remoteBaseDir,
                    ["filesSubdirectory"] = "files",
                    ["entryCount"] = 0,
                    ["entries"] = entriesArr
                };
            }

            mutateManifest(rootObj, entriesArr, nowUtc);
            JsonArray finalEntriesArr = rootObj["entries"] as JsonArray ?? entriesArr;
            rootObj["entryCount"] = finalEntriesArr.Count;
            rootObj["updatedAtUtc"] = nowUtc;

            string serialized = rootObj.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            string tmpManifest = BuildIndependentLocalTempPath(manifestPath);
            try
            {
                File.WriteAllText(tmpManifest, serialized, new UTF8Encoding(false));
                File.Move(tmpManifest, manifestPath, overwrite: true);

                // ロック内で永続保存後の整合を再読込照合
                string verifyJson = File.ReadAllText(manifestPath, Encoding.UTF8);
                var verifyRoot = JsonNode.Parse(verifyJson) as JsonObject;
                if (verifyRoot?["entries"] is not JsonArray verifyArr || !verifyPersistedEntries(verifyArr))
                {
                    throw new IOException($"更新後のバックアップマニフェスト (manifest.json) の再読込照合に失敗しました: {manifestPath}");
                }
                return true;
            }
            catch
            {
                TryDeleteFile(tmpManifest);
                throw;
            }
        });
    }

    internal static (string SnapshotDir, string ManifestPath) UpdateBackupManifestAfterAutoRecoveryStrict(
        string originalBackupPath,
        UploadJournalEntry entry,
        FtpConnectionInfo info,
        string recoveredLocalPath,
        string persistedSha,
        long downloadedSz)
    {
        var (snapshotDir, manifestPath) = ResolveBackupManifestLocationForRecovery(entry, info, originalBackupPath);
        string newRelPath = Path.GetRelativePath(snapshotDir, recoveredLocalPath).Replace('\\', '/');
        string canonicalRemote = entry.RemotePath;
        string virtualRemote = TryToVirtualRemotePath(info, entry.RemotePath, out var vPath) ? vPath : entry.RemotePath;

        MutateBackupManifestLockedStrict(
            snapshotDir,
            manifestPath,
            info,
            info.Host,
            "/",
            mutateManifest: (_, entriesArr, recoveredAtUtc) =>
            {
                JsonObject? matchedEntry = null;
                foreach (var node in entriesArr)
                {
                    if (node is JsonObject obj)
                    {
                        string rp = obj["remotePath"]?.GetValue<string>() ?? "";
                        if (string.Equals(rp, canonicalRemote, StringComparison.Ordinal) ||
                            string.Equals(rp, virtualRemote, StringComparison.Ordinal))
                        {
                            matchedEntry = obj;
                            break;
                        }
                    }
                }

                if (matchedEntry != null)
                {
                    matchedEntry["relativeBackupPath"] = newRelPath;
                    matchedEntry["originalSize"] = downloadedSz;
                    matchedEntry["sha256"] = persistedSha;
                    matchedEntry["wasRebackedUpBeforeUpload"] = true;
                    matchedEntry["recoveredByAutoRecovery"] = true;
                    matchedEntry["recoveredAtUtc"] = recoveredAtUtc;
                }
                else
                {
                    entriesArr.Add(new JsonObject
                    {
                        ["remotePath"] = virtualRemote,
                        ["relativeBackupPath"] = newRelPath,
                        ["originalSize"] = downloadedSz,
                        ["remoteModifiedUtc"] = "",
                        ["sha256"] = persistedSha,
                        ["renamedForWindows"] = true,
                        ["wasRebackedUpBeforeUpload"] = true,
                        ["recoveredByAutoRecovery"] = true,
                        ["recoveredAtUtc"] = recoveredAtUtc
                    });
                }
            },
            verifyPersistedEntries: verifyArr => verifyArr.Any(n =>
                n is JsonObject o &&
                string.Equals(o["relativeBackupPath"]?.GetValue<string>(), newRelPath, StringComparison.Ordinal) &&
                string.Equals(o["sha256"]?.GetValue<string>(), persistedSha, StringComparison.OrdinalIgnoreCase)),
            validateInsideLock: () =>
            {
                ValidateNoReparsePointInPathHierarchy(snapshotDir, recoveredLocalPath);
                var pathCmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (string.Equals(Path.GetFullPath(recoveredLocalPath), Path.GetFullPath(manifestPath), pathCmp))
                {
                    throw new IOException($"復元ファイルパスと管理用 manifest.json パスが衝突しているため中止しました: {manifestPath}");
                }
            });

        return (snapshotDir, manifestPath);
    }

    internal static async Task<LocalBackupRecoveryResult> TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync(
        IRemoteStorageClient client,
        FtpConnectionInfo info,
        UploadJournalEntry entry,
        Action<string> log,
        CancellationToken ct)
    {
        if (entry == null || entry.LocalBackupRequirement != LocalBackupRequirement.Required || string.IsNullOrWhiteSpace(entry.OldRemotePath))
        {
            return new LocalBackupRecoveryResult(LocalBackupRecoveryStatus.Failed, Detail: "バックアップ再取得の前提条件を満たしていません。");
        }
        if (string.IsNullOrWhiteSpace(entry.LocalBackupPath))
        {
            return new LocalBackupRecoveryResult(LocalBackupRecoveryStatus.Failed, Detail: "PC 側バックアップ保存先パスが記録されていません。");
        }

        string? backupDir = Path.GetDirectoryName(entry.LocalBackupPath);
        if (string.IsNullOrWhiteSpace(backupDir))
        {
            return new LocalBackupRecoveryResult(LocalBackupRecoveryStatus.Failed, Detail: "PC 側バックアップ保存先フォルダを特定できません。");
        }

        string tmpPath = "";
        try
        {
            Directory.CreateDirectory(backupDir);
            ValidateNoReparsePointFromRoot(backupDir);

            string fileName = Path.GetFileName(entry.LocalBackupPath);
            if (string.IsNullOrWhiteSpace(fileName)) fileName = "recovered_old.bin";
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
            tmpPath = Path.Combine(backupDir, $".ftpdx_autorec_bk_{Guid.NewGuid():N}.tmp");

            string oldClientPath = ResolveClientPathOrThrow(info, entry.OldRemotePath);
            var st = await client.DownloadFileAsync(tmpPath, oldClientPath, null, ct);
            if (st != FtpStatus.Success || !File.Exists(tmpPath))
            {
                TryDeleteFile(tmpPath);
                return new LocalBackupRecoveryResult(LocalBackupRecoveryStatus.Failed, Detail: $"サーバー旧版のダウンロードに失敗しました ({st})。");
            }

            long downloadedSz = new FileInfo(tmpPath).Length;
            long expectedSz = entry.LocalBackupSize >= 0 ? entry.LocalBackupSize : entry.OriginalSize;
            string sha = ComputeFileSha256Strict(tmpPath);

            bool hasExpectedSha = !string.IsNullOrWhiteSpace(entry.LocalBackupSha256);
            bool matchesOriginalSha = hasExpectedSha &&
                                      string.Equals(sha, entry.LocalBackupSha256.Trim(), StringComparison.OrdinalIgnoreCase);
            bool matchesExpectedSize = expectedSz < 0 || downloadedSz == expectedSz;

            // P1-02 (v1.2.8): 元の期待 SHA-256 または期待サイズと一致しない場合は「復元成功」とみなさず、
            // 元の期待ハッシュ・パス・サイズを一切上書きしないまま別名ファイルとして保全し、PreservedDifferentVersion を返す。
            if (!matchesOriginalSha || !matchesExpectedSize)
            {
                // P2-02 (v1.2.12): 長いファイル名（半角英数字・日本語マルチバイト含む）でもファイルシステム上限 (255 バイト／文字) を超えないよう安全に切り詰める
                string diffFileName = BuildBoundedFileNameWithSuffix(fileName, $".different_version_{stamp}", preserveExtension: false);
                string diffDest = Path.Combine(backupDir, diffFileName);
                ValidateNoReparsePointFromRoot(backupDir);
                File.Move(tmpPath, diffDest, overwrite: true);
                string persistedDiffSha = ComputeFileSha256Strict(diffDest);
                if (!string.Equals(persistedDiffSha, sha, StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteFile(diffDest);
                    return new LocalBackupRecoveryResult(LocalBackupRecoveryStatus.Failed, Detail: "別版保全ファイルの SHA-256 再検証に失敗しました。");
                }

                string expectedDesc = hasExpectedSha ? entry.LocalBackupSha256[..Math.Min(12, entry.LocalBackupSha256.Length)] : "(未記録)";
                string detail = $"サーバー旧版 ({entry.OldRemotePath}) の SHA-256 ({persistedDiffSha[..12]}..., {downloadedSz:N0} B) が元の期待値 ({expectedDesc}..., {expectedSz} B) と一致しなかったため別名で保全しました: {diffDest}";
                log($"[自動復旧・別版保全・要手動確認] {detail}");
                return new LocalBackupRecoveryResult(
                    LocalBackupRecoveryStatus.PreservedDifferentVersion,
                    PreservedLocalPath: diffDest,
                    ActualSha256: persistedDiffSha,
                    ActualSize: downloadedSz,
                    Detail: detail);
            }

            // P2-02 (v1.2.12): 長いファイル名（半角英数字・日本語マルチバイト含む）でもファイルシステム上限 (255 バイト／文字) を超えないよう安全に切り詰める
            string recoveredFileName = BuildBoundedFileNameWithSuffix(fileName, $".recovered_{stamp}", preserveExtension: false);
            string destPath = Path.Combine(backupDir, recoveredFileName);
            ValidateNoReparsePointFromRoot(backupDir);
            File.Move(tmpPath, destPath, overwrite: true);
            string persistedSha = ComputeFileSha256Strict(destPath);
            if (!string.Equals(persistedSha, entry.LocalBackupSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFile(destPath);
                return new LocalBackupRecoveryResult(LocalBackupRecoveryStatus.Failed, Detail: "復元後ファイルの SHA-256 再検証に失敗しました。");
            }

            // P2-02 (v1.2.9): manifest.json の参照先・SHA-256 更新と再読込照合に成功した後にのみ、
            // 復旧ジャーナルの LocalBackupPath 更新と MatchedOriginal 返却を行う（マニフェスト更新失敗時はサーバー旧版を保護する）。
            string originalBackupPath = entry.LocalBackupPath;
            var (resolvedSnapDir, updatedManifestPath) = UpdateBackupManifestAfterAutoRecoveryStrict(
                originalBackupPath, entry, info, destPath, persistedSha, downloadedSz);

            entry.LocalBackupPath = destPath;
            entry.LocalBackupSize = downloadedSz;
            entry.LocalBackupSnapshotDir = resolvedSnapDir;
            entry.LocalBackupManifestPath = updatedManifestPath;
            UploadRecoveryJournal.UpsertStrict(entry);
            log($"[自動復旧・PCバックアップ再取得完了] サーバー旧版 ({entry.OldRemotePath}) から元の SHA-256 一致を確認し manifest.json ({updatedManifestPath}) も更新しました ({downloadedSz:N0} B): {destPath}");
            return new LocalBackupRecoveryResult(
                LocalBackupRecoveryStatus.MatchedOriginal,
                PreservedLocalPath: destPath,
                ActualSha256: persistedSha,
                ActualSize: downloadedSz);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryDeleteFile(tmpPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteFile(tmpPath);
            log($"[自動復旧・PCバックアップ再取得エラー] {entry.RemotePath}: {ex.Message}");
            return new LocalBackupRecoveryResult(LocalBackupRecoveryStatus.Failed, Detail: ex.Message);
        }
    }

    private static async Task RecoverPendingJournalEntriesAsync(
        FtpConnectionInfo info,
        FtpProfile? profile,
        FtpEncryptionMode? lockedEnc,
        string activeSessionId,
        Action<string> log,
        CancellationToken ct)
    {
        string resourceKey = BuildResourceKey(info);
        List<UploadJournalEntry> pending;
        try
        {
            pending = UploadRecoveryJournal.LoadForResourceStrict(resourceKey);
        }
        catch (Exception ex)
        {
            log($"[自動復旧警告] {ex.Message}");
            return;
        }
        if (pending.Count == 0) return;

        pending = pending.Where(e => TryToVirtualRemotePath(info, e.RemotePath, out _)).ToList();
        if (pending.Count == 0) return;

        // フィルタ: PathOperationLock 以外の未解決復旧対象を抽出（Dead プロセスのみ所有権取得対象）
        var candidates = pending
            .Where(e => e.State != UploadJournalState.ManualReviewRequired &&
                        UploadRecoveryJournal.GetOwnerLiveness(e) == OwnerLivenessState.Dead)
            .ToList();

        int manualCount = pending.Count(e => e.State == UploadJournalState.ManualReviewRequired);
        int activeOrUnknown = pending.Count - candidates.Count - manualCount;
        if (activeOrUnknown > 0)
        {
            log($"[自動復旧] 他プロセス実行中または生存確認不能の {activeOrUnknown} 件を保護のためスキップしました。");
        }
        if (manualCount > 0)
        {
            log($"[自動復旧] 手動確認待ち(ManualReviewRequired)が {manualCount} 件あります。「コマンド → 復旧保留の確認・解決...」から確認してください。");
        }
        if (candidates.Count == 0) return;

        log($"[自動復旧] 前回中断された安全アップロードの復旧候補 {candidates.Count} 件を排他取得・検証します...");
        IRemoteStorageClient? client = null;
        try
        {
            client = CreateClient(info);
            await ConnectClientAsync(client, info, profile, ct, lockedEnc);

            foreach (var cand in candidates)
            {
                ct.ThrowIfCancellationRequested();

                // P1-06: ネットワーク操作の前に Mutex 内で原子的に所有権を取得（同時復旧を完全防止）
                if (!UploadRecoveryJournal.TryClaimForRecoveryStrict(cand.Id, activeSessionId, out var entry) || entry == null)
                {
                    continue;
                }

                bool entryRemoved = false;
                try
                {
                    var recOps = new AutoRecoveryRemoteOps
                    {
                        CheckExistsThreeStateAsync = (path, isInternal, token) =>
                            CheckRemoteFileExistsThreeStateAsync(client, ResolveClientPathOrThrow(info, path), token, isManagedInternalTempFile: isInternal),
                        GetVerifiedRemoteSizeAsync = (path, token) =>
                            TryGetVerifiedRemoteFileSizeAsync(client, ResolveClientPathOrThrow(info, path), token),
                        DeleteFileAsync = (path, token) =>
                            client.DeleteFileAsync(ResolveClientPathOrThrow(info, path), token),
                        RenameAsync = (src, dst, token) =>
                            client.RenameAsync(ResolveClientPathOrThrow(info, src), ResolveClientPathOrThrow(info, dst), token, isDirectory: false),
                        EnsureRemoteFileDeletedStrictAsync = (path, desc, isInternal, token) =>
                            EnsureRemoteFileDeletedStrictAsync(
                                client,
                                ResolveClientPathOrThrow(info, path),
                                desc,
                                token,
                                isManagedInternalTempFile: isInternal,
                                verifyPreDeleteCondition: (entry.LocalBackupRequirement != LocalBackupRequirement.NotRequired && string.Equals(path, entry.OldRemotePath, StringComparison.Ordinal))
                                    ? () => IsJournalLocalBackupIntact(entry)
                                    : null),
                        VerifyLocalBackupIntact = IsJournalLocalBackupIntact,
                        TryRecoverLocalBackupFromOldAsync = (e, token) =>
                            TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync(client, info, e, log, token)
                    };
                    entryRemoved = await RecoverSinglePendingUploadCoreAsync(entry, recOps, log, ct);
                }
                catch (Exception ex)
                {
                    log($"[自動復旧保留] {entry.RemotePath}: {ex.Message}");
                }
                finally
                {
                    if (!entryRemoved)
                    {
                        UploadRecoveryJournal.ReleaseClaimStrict(entry.Id);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            log($"[自動復旧警告] 復旧接続に失敗しました: {ex.Message}");
        }
        finally
        {
            if (client != null) try { await client.DisposeAsync(); } catch { }
        }
    }

    private async Task RunKeepAliveLoopAsync(Action<string> log, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (Volatile.Read(ref _disposed) != 0) break;
                if (!await _browseLock.WaitAsync(0, ct)) continue;
                try
                {
                    if (_connInfo == null) continue;

                    if (_browseClient != null && _browseClient.IsConnected)
                    {
                        await _browseClient.SendKeepAliveAsync(ct);
                    }
                    else
                    {
                        ConnectionStateChanged?.Invoke("Reconnecting");
                        await ReconnectBrowseClientInternalAsync(ct);
                        ConnectionStateChanged?.Invoke("Connected");
                        log("Keep-Alive: 切断状態を検知し自動再接続しました");
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch
                {
                    // ハーフオープン状態のソケットを確実に破棄して即再接続を試みる
                    ConnectionStateChanged?.Invoke("Reconnecting");
                    try
                    {
                        await ReconnectBrowseClientInternalAsync(ct);
                        ConnectionStateChanged?.Invoke("Connected");
                        log("Keep-Alive: 接続異常を検知し自動復旧しました");
                    }
                    catch
                    {
                        if (_browseClient != null)
                        {
                            try { await _browseClient.DisposeAsync(); } catch { }
                            _browseClient = null;
                        }
                    }
                }
                finally
                {
                    try { _browseLock.Release(); } catch (ObjectDisposedException) { }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task ReconnectBrowseClientInternalAsync(CancellationToken ct)
    {
        if (_connInfo == null) throw new InvalidOperationException("サーバーに接続されていません。");
        if (_browseClient != null)
        {
            try { await _browseClient.DisposeAsync(); } catch { }
            _browseClient = null;
        }
        _browseClient = CreateClient(_connInfo);
        _negotiatedProfile = await ConnectClientAsync(_browseClient, _connInfo, _negotiatedProfile, ct, _establishedEncryptionMode);
    }

    private async Task<T> ExecuteBrowseReadWithAutoReconnectAsync<T>(Func<IRemoteStorageClient, Task<T>> op, CancellationToken ct)
    {
        await _browseLock.WaitAsync(ct);
        try
        {
            if (_browseClient == null || !_browseClient.IsConnected)
            {
                ConnectionStateChanged?.Invoke("Reconnecting");
                await ReconnectBrowseClientInternalAsync(ct);
                ConnectionStateChanged?.Invoke("Connected");
            }

            try
            {
                return await op(_browseClient!);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                ConnectionStateChanged?.Invoke("Reconnecting");
                await ReconnectBrowseClientInternalAsync(ct);
                ConnectionStateChanged?.Invoke("Connected");
                return await op(_browseClient!);
            }
        }
        finally
        {
            _browseLock.Release();
        }
    }

    private async Task<T> ExecuteBrowseMutationLockedAsync<T>(
        Func<IRemoteStorageClient, Func<CancellationToken, Task>, Task<T>> action,
        CancellationToken ct)
    {
        await _browseLock.WaitAsync(ct);
        try
        {
            if (_browseClient == null || !_browseClient.IsConnected)
            {
                ConnectionStateChanged?.Invoke("Reconnecting");
                await ReconnectBrowseClientInternalAsync(ct);
                ConnectionStateChanged?.Invoke("Connected");
            }

            async Task ReconnectForVerifyAsync(CancellationToken token)
            {
                ConnectionStateChanged?.Invoke("Reconnecting");
                await ReconnectBrowseClientInternalAsync(token);
                ConnectionStateChanged?.Invoke("Connected");
            }

            return await action(_browseClient!, ReconnectForVerifyAsync);
        }
        finally
        {
            _browseLock.Release();
        }
    }

    internal static bool IsDirectoryListingPermissionDenied(Exception ex)
    {
        for (Exception? cur = ex; cur != null; cur = cur.InnerException)
        {
            if (cur is UnauthorizedAccessException) return true;
            if (cur.GetType().Name.Equals("SftpPermissionDeniedException", StringComparison.Ordinal)) return true;
            if (cur is RemoteProtocolRejectionException rejEx)
            {
                if (!string.Equals(rejEx.StatusCode?.Trim(), "550", StringComparison.Ordinal)) continue;
                string m = rejEx.Message ?? "";
                if (m.Contains("denied", StringComparison.OrdinalIgnoreCase) ||
                    m.Contains("permission", StringComparison.OrdinalIgnoreCase) ||
                    m.Contains("not allowed", StringComparison.OrdinalIgnoreCase) ||
                    m.Contains("forbidden", StringComparison.OrdinalIgnoreCase) ||
                    m.Contains("access", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            if (cur is FtpCommandException cmdEx && string.Equals(cmdEx.CompletionCode?.Trim(), "550", StringComparison.Ordinal))
            {
                string m = cmdEx.Message ?? "";
                if (m.Contains("denied", StringComparison.OrdinalIgnoreCase) ||
                    m.Contains("permission", StringComparison.OrdinalIgnoreCase) ||
                    m.Contains("not allowed", StringComparison.OrdinalIgnoreCase) ||
                    m.Contains("forbidden", StringComparison.OrdinalIgnoreCase) ||
                    m.Contains("access", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            if (cur is IOException ioEx && !string.IsNullOrEmpty(ioEx.Message))
            {
                string m = ioEx.Message;
                if (m.Contains("550", StringComparison.Ordinal) &&
                    (m.Contains("denied", StringComparison.OrdinalIgnoreCase) ||
                     m.Contains("permission", StringComparison.OrdinalIgnoreCase) ||
                     m.Contains("forbidden", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
        }
        return false;
    }

    internal static bool IsFtpProtocolRejection(Exception ex)
    {
        if (FindRemoteAuthenticationException(ex) != null) return true;
        var rej = FindRemoteProtocolRejectionException(ex);
        if (rej != null)
        {
            // P2-04 (v1.2.4): FTP 421 (サービス終了・制御接続切断) は一時障害／適用不確定であり確定拒否ではない
            if (string.Equals(rej.StatusCode?.Trim(), "421", StringComparison.Ordinal)) return false;
            return true;
        }
        var ftpEx = FindFtpCommandException(ex);
        return ftpEx != null && !string.IsNullOrWhiteSpace(ftpEx.CompletionCode) && ftpEx.CompletionCode.StartsWith('5');
    }

    private static RemoteAuthenticationException? FindRemoteAuthenticationException(Exception ex)
    {
        Exception? cur = ex;
        while (cur != null)
        {
            if (cur is RemoteAuthenticationException authEx) return authEx;
            cur = cur.InnerException;
        }
        return null;
    }

    private static RemoteProtocolRejectionException? FindRemoteProtocolRejectionException(Exception ex)
    {
        Exception? cur = ex;
        while (cur != null)
        {
            if (cur is RemoteProtocolRejectionException rejEx) return rejEx;
            cur = cur.InnerException;
        }
        return null;
    }

    public IReadOnlyList<UnsupportedRemoteEntry> LastBrowseUnsupportedEntries { get; private set; } = Array.Empty<UnsupportedRemoteEntry>();

    public Task<FtpListItem[]> ListDirectoryAsync(string remotePath, CancellationToken ct)
    {
        string exact = ValidateExactRemotePath(remotePath);
        return ExecuteBrowseReadWithAutoReconnectAsync(
            async c =>
            {
                bool hiddenWarn = false;
                var items = await c.GetListingAllEntriesStrictAsync(exact, onWarning: _ => hiddenWarn = true, ct);
                LastBrowseUnsupportedEntries = c.LastListingUnsupportedEntries;
                LastListingHiddenFilesMayBeIncomplete = hiddenWarn;
                return items;
            }, ct);
    }

    public Task<bool> CreateDirectoryAsync(string remotePath, CancellationToken ct)
    {
        EnsureNotReadOnlyOrThrow("フォルダ作成");
        string exact = ValidateExactRemotePath(remotePath);
        return ExecuteBrowseMutationLockedAsync(
            (_, reconnect) => FtpSafeMutationExecutor.ExecuteCreateDirectoryWithVerificationAsync(
                exact,
                token => _browseClient!.CreateDirectoryAsync(exact, force: false, token),
                reconnect,
                (p, token) => CheckRemoteDirectoryExistsStrictlyAsync(_browseClient!, p, token),
                IsFtpProtocolRejection,
                ct),
            ct);
    }

    public Task<RemoteFileExistence> CheckRemoteItemExistsAsync(string remotePath, CancellationToken ct)
    {
        string exact = ValidateExactRemotePath(remotePath);
        return ExecuteBrowseReadWithAutoReconnectAsync(
            c => CheckRemoteItemExistsThreeStateAsync(c, exact, ct), ct);
    }

    public async Task<bool> RemoteItemExistsAsync(string remotePath, CancellationToken ct)
    {
        var st = await CheckRemoteItemExistsAsync(remotePath, ct);
        return st != RemoteFileExistence.NotFound;
    }

    public Task<bool> RemoteDirectoryExistsAsync(string remotePath, CancellationToken ct)
    {
        string exact = ValidateExactRemotePath(remotePath);
        return ExecuteBrowseReadWithAutoReconnectAsync(
            c => c.DirectoryExistsAsync(exact, ct), ct);
    }

    public record RecoveryCandidateItem(
        string Kind,
        string RemotePath,
        RemoteFileExistence Existence,
        long Size,
        DateTime ModifiedUtc);

    public record RecoveryRemoteStatus(
        UploadJournalEntry Entry,
        RemoteFileExistence MainExistence,
        long MainSize,
        DateTime MainModifiedUtc,
        RemoteFileExistence OldExistence,
        long OldSize,
        DateTime OldModifiedUtc,
        RemoteFileExistence TempExistence,
        long TempSize,
        DateTime TempModifiedUtc,
        RemoteFileExistence StagedCurrentExistence,
        long StagedCurrentSize,
        DateTime StagedCurrentModifiedUtc,
        List<string> ExistingStagedCurrentHistory,
        List<RecoveryCandidateItem> Candidates);

    /// <summary>
    /// P2-02 (v1.4.2): GUI スレッドをブロックせずにバックグラウンドスレッドで未解決復旧件数を取得し、
    /// 取得成功 (Loaded) と排他ロックタイムアウト・破損等の取得失敗 (Failed) を明確に区別して返す。
    /// </summary>
    public Task<PendingRecoveryBadgeState> CheckPendingRecoveryBadgeAsync(CancellationToken ct = default)
    {
        if (!IsConfigured)
            return Task.FromResult(new PendingRecoveryBadgeState(PendingRecoveryCheckStatus.Unknown, 0));

        return EvaluatePendingRecoveryBadgeAsync(() => GetPendingRecoveryEntries().Count, ct);
    }

    /// <summary>
    /// P2-03 (v1.4.5): 読み取り専用接続時の復旧ジャーナル確認を安全に実行する。
    /// 取得失敗 (Failed) や例外時も接続状態・KeepAlive・読み取り専用保護を破壊せず、
    /// Deferred=true かつ Failed 状態を返して GUI バッジへ確実に伝える。
    /// </summary>
    internal static async Task<(bool Deferred, PendingRecoveryBadgeState State)> EvaluateReadOnlyConnectRecoveryDeferralAsync(
        Func<CancellationToken, Task<PendingRecoveryBadgeState>> checkBadgeAsync,
        Action<string> log,
        CancellationToken ct)
    {
        PendingRecoveryBadgeState state;
        try
        {
            state = await checkBadgeAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            state = new PendingRecoveryBadgeState(PendingRecoveryCheckStatus.Failed, 0, ex.Message);
        }

        if (state.Status == PendingRecoveryCheckStatus.Failed)
        {
            log($"[読み取り専用保護・復旧状態確認不可] 復旧ジャーナルの読み込みに失敗したため自動復旧を保留しました（読み取り専用接続・変更禁止は維持されます）: {state.ErrorMessage}");
            return (true, state);
        }

        if (state.Status == PendingRecoveryCheckStatus.Loaded && state.Count > 0)
        {
            log($"[読み取り専用保護・自動復旧保留] 読み取り専用モードのため、未解決の復旧ジャーナル {state.Count:N0} 件に対する自動復旧（サーバー変更）を保留しました。ジャーナルは削除せず安全に保持しています。");
            return (true, state);
        }

        return (false, state);
    }

    internal static Task<PendingRecoveryBadgeState> EvaluatePendingRecoveryBadgeAsync(
        Func<int> loadPendingCount,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                int count = Math.Max(0, loadPendingCount());
                return new PendingRecoveryBadgeState(PendingRecoveryCheckStatus.Loaded, count);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new PendingRecoveryBadgeState(PendingRecoveryCheckStatus.Failed, 0, ex.Message);
            }
        }, ct);
    }

    /// <summary>
    /// P2-01 (v1.4.3): GUI スレッドを排他ロック待機でブロックせずに未解決復旧ジャーナル一覧を非同期取得する。
    /// </summary>
    public Task<List<UploadJournalEntry>> GetPendingRecoveryEntriesAsync(CancellationToken ct = default)
        => Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            return GetPendingRecoveryEntries();
        }, ct);

    public List<UploadJournalEntry> GetPendingRecoveryEntries()
    {
        var info = _connInfo;
        string resKey = ActiveResourceKey;
        if (info == null || string.IsNullOrEmpty(resKey)) return new List<UploadJournalEntry>();
        return UploadRecoveryJournal.LoadForResourceStrict(resKey)
            .Where(e => e.State != UploadJournalState.PathOperationLock &&
                        TryToVirtualRemotePath(info, e.RemotePath, out _))
            .ToList();
    }

    public async Task<RecoveryRemoteStatus> InspectRecoveryEntryAsync(UploadJournalEntry entry, CancellationToken ct)
    {
        var info = _connInfo ?? throw new InvalidOperationException("サーバーに接続してください。");
        IRemoteStorageClient? client = null;
        try
        {
            client = CreateClient(info);
            await ConnectClientAsync(client, info, _negotiatedProfile, ct, _establishedEncryptionMode);

            var candidates = new List<RecoveryCandidateItem>();

            async Task<(RemoteFileExistence Ex, long Sz, DateTime Mod)> ProbeAsync(string path, bool isInternal)
            {
                if (string.IsNullOrWhiteSpace(path)) return (RemoteFileExistence.NotFound, -1, DateTime.MinValue);
                if (!TryToVirtualRemotePath(info, path, out string clientPath))
                {
                    return (RemoteFileExistence.Unknown, -1, DateTime.MinValue);
                }
                var ex = await CheckRemoteFileExistsThreeStateAsync(client, clientPath, ct, isManagedInternalTempFile: isInternal);
                long sz = ex == RemoteFileExistence.Exists ? await TryGetVerifiedRemoteFileSizeAsync(client, clientPath, ct) : -1;
                DateTime mod = DateTime.MinValue;
                if (ex == RemoteFileExistence.Exists) { try { mod = await client.GetModifiedTimeUtcAsync(clientPath, ct); } catch { } }
                return (ex, sz, mod);
            }

            var (mainEx, mainSz, mainMod) = await ProbeAsync(entry.RemotePath, false);
            candidates.Add(new RecoveryCandidateItem("MAIN", entry.RemotePath, mainEx, mainSz, mainMod));

            var (oldEx, oldSz, oldMod) = await ProbeAsync(entry.OldRemotePath, true);
            if (!string.IsNullOrWhiteSpace(entry.OldRemotePath))
                candidates.Add(new RecoveryCandidateItem("OLD", entry.OldRemotePath, oldEx, oldSz, oldMod));

            var (tmpEx, tmpSz, tmpMod) = await ProbeAsync(entry.TempRemotePath, true);
            if (!string.IsNullOrWhiteSpace(entry.TempRemotePath))
                candidates.Add(new RecoveryCandidateItem("TEMP", entry.TempRemotePath, tmpEx, tmpSz, tmpMod));

            var (curEx, curSz, curMod) = await ProbeAsync(entry.StagedCurrentMainRemotePath, true);
            if (!string.IsNullOrWhiteSpace(entry.StagedCurrentMainRemotePath))
                candidates.Add(new RecoveryCandidateItem("CUR", entry.StagedCurrentMainRemotePath, curEx, curSz, curMod));

            var existingHist = new List<string>();
            if (entry.StagedCurrentMainHistory != null)
            {
                int histNo = 1;
                foreach (string hp in entry.StagedCurrentMainHistory)
                {
                    if (string.IsNullOrWhiteSpace(hp)) continue;
                    var (hEx, hSz, hMod) = await ProbeAsync(hp, true);
                    candidates.Add(new RecoveryCandidateItem($"HIST#{histNo++}", hp, hEx, hSz, hMod));
                    if (hEx != RemoteFileExistence.NotFound) existingHist.Add($"{hp} ({hEx})");
                }
            }

            return new RecoveryRemoteStatus(
                entry, mainEx, mainSz, mainMod,
                oldEx, oldSz, oldMod,
                tmpEx, tmpSz, tmpMod,
                curEx, curSz, curMod,
                existingHist,
                candidates);
        }
        finally
        {
            if (client != null) try { await client.DisposeAsync(); } catch { }
        }
    }

    public record ExpectedCandidateMetadata(
        string RemotePath,
        long Size,
        DateTime ModifiedUtc,
        RemoteFileExistence ExpectedExistence = RemoteFileExistence.Exists);

    public record RecoveryExportFileRecord(
        string Kind,
        string RemotePath,
        string SavedFileName,
        string Status,
        long ActualSize,
        string Sha256,
        long InspectedSize,
        string InspectedModifiedUtc,
        string Error,
        string IntegrityVerification = "",
        bool MatchedInspectedSize = false);

    internal static string? ValidateCandidateMetadataMatch(
        ExpectedCandidateMetadata expected,
        RemoteFileExistence liveExistence,
        long liveSize,
        DateTime liveModifiedUtc)
    {
        if (liveExistence == RemoteFileExistence.DirectoryConflict)
        {
            return $"対象パス ({expected.RemotePath}) に通常ファイルではなくディレクトリが存在するため安全のため操作を中止しました。";
        }
        if (liveExistence == RemoteFileExistence.Unknown)
        {
            return $"対象ファイル ({expected.RemotePath}) の最新状態を確認できないため中止しました。";
        }
        if (expected.ExpectedExistence == RemoteFileExistence.Unknown)
        {
            return $"対象ファイル ({expected.RemotePath}) の事前確認状態が未確定のため中止しました。再度「サーバー状態を確認」を実行してください。";
        }
        if (expected.ExpectedExistence == RemoteFileExistence.NotFound)
        {
            if (liveExistence == RemoteFileExistence.NotFound) return null;
            return $"確認時には存在しなかったファイル ({expected.RemotePath}) がサーバー上に新規出現しました。再度「サーバー状態を確認」を実行してください。";
        }
        if (liveExistence == RemoteFileExistence.NotFound)
        {
            return $"対象ファイル ({expected.RemotePath}) は確認後にサーバー上から消失しました。再度「サーバー状態を確認」を実行してください。";
        }
        if (expected.Size >= 0 && (liveSize < 0 || liveSize != expected.Size))
        {
            return $"対象ファイル ({expected.RemotePath}) のサイズが確認時から変更されています (確認時: {expected.Size} B / 現在: {liveSize} B)。再度「サーバー状態を確認」を実行してください。";
        }
        if (expected.ModifiedUtc > DateTime.MinValue &&
            (liveModifiedUtc <= DateTime.MinValue || liveModifiedUtc != expected.ModifiedUtc))
        {
            return $"対象ファイル ({expected.RemotePath}) の更新日時が確認時から変更されています。再度「サーバー状態を確認」を実行してください。";
        }
        return null;
    }

    private static async Task VerifyExpectedCandidatesUnchangedAsync(
        IRemoteStorageClient client,
        FtpConnectionInfo info,
        string mainRemotePath,
        IReadOnlyList<ExpectedCandidateMetadata>? expectedList,
        CancellationToken ct)
    {
        if (expectedList == null || expectedList.Count == 0) return;
        foreach (var exp in expectedList)
        {
            if (string.IsNullOrWhiteSpace(exp.RemotePath)) continue;
            bool isInternal = !string.Equals(exp.RemotePath, mainRemotePath, StringComparison.Ordinal);
            string clientPath = ResolveClientPathOrThrow(info, exp.RemotePath);
            var liveEx = await CheckRemoteFileExistsThreeStateAsync(client, clientPath, ct, isManagedInternalTempFile: isInternal);
            long liveSz = liveEx == RemoteFileExistence.Exists ? await TryGetVerifiedRemoteFileSizeAsync(client, clientPath, ct) : -1;
            DateTime liveMod = DateTime.MinValue;
            if (liveEx == RemoteFileExistence.Exists)
            {
                try { liveMod = await client.GetModifiedTimeUtcAsync(clientPath, ct); } catch { }
            }
            string? mismatch = ValidateCandidateMetadataMatch(exp, liveEx, liveSz, liveMod);
            if (!string.IsNullOrEmpty(mismatch))
            {
                throw new IOException(mismatch);
            }
        }
    }

    internal static void WriteRecoveryExportManifestAtomic(
        string outDir,
        string entryId,
        string host,
        int port,
        string user,
        string targetRemotePath,
        bool completedAll,
        IReadOnlyList<RecoveryExportFileRecord> records)
    {
        string manifestPath = Path.Combine(outDir, "recovery_export_manifest.json");
        int savedCount = records.Count(r => string.Equals(r.Status, "Saved", StringComparison.Ordinal));
        int failedCount = records.Count(r => string.Equals(r.Status, "Failed", StringComparison.Ordinal));
        var manifestObj = new
        {
            exportedAtUtc = DateTime.UtcNow.ToString("O"),
            entryId,
            host,
            port,
            user,
            targetRemotePath,
            completedAll,
            savedCount,
            failedCount,
            files = records.Select(r => new
            {
                kind = r.Kind,
                remotePath = r.RemotePath,
                savedFileName = r.SavedFileName,
                status = r.Status,
                actualSize = r.ActualSize,
                sha256 = r.Sha256,
                inspectedSize = r.InspectedSize,
                inspectedModifiedUtc = r.InspectedModifiedUtc,
                integrityVerification = r.IntegrityVerification,
                matchedInspectedSize = r.MatchedInspectedSize,
                error = r.Error
            }).ToList()
        };
        string tmpManifest = BuildIndependentLocalTempPath(manifestPath);
        try
        {
            File.WriteAllText(tmpManifest, JsonSerializer.Serialize(manifestObj, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            File.Move(tmpManifest, manifestPath, overwrite: true);
        }
        catch
        {
            TryDeleteFile(tmpManifest);
            throw;
        }
    }

    /// <summary>
    /// P2-06 / P2-07: 復旧候補ファイルを一意フォルダへ上書き禁止で保存し、
    /// 各ファイルの実サイズ・実SHA-256を1件ごとにマニフェストへ逐次更新する（途中失敗でも整合性を保証）。
    /// </summary>
    /// <summary>
    /// P2-06: 復旧候補エクスポート前の通常ファイル確認検証。-2（通常ファイル確認失敗）を単なるサイズ不明(-1)と区別して拒否する。
    /// </summary>
    internal static void ValidateExportCandidateKindBeforeDownload(long remoteSizeBefore, string remotePath)
    {
        if (remoteSizeBefore < -1)
        {
            throw new IOException($"復旧候補 ({remotePath}) を通常ファイルとして確認できなかったためエクスポートを中止しました（リンク・ディレクトリ・確認不能等）。");
        }
    }

    internal static string ValidateExportCandidateAfterDownload(
        long remoteSizeBefore,
        long remoteSizeAfter,
        long actualSize,
        DateTime remoteModBefore,
        DateTime remoteModAfter,
        string remotePath)
    {
        if (remoteSizeBefore < -1 || remoteSizeAfter < -1)
        {
            throw new IOException($"ダウンロード前後の検証で復旧候補 ({remotePath}) を通常ファイルとして確認できなかったため保存を中止しました (before={remoteSizeBefore}, after={remoteSizeAfter})。");
        }
        if (remoteSizeBefore >= 0 && actualSize != remoteSizeBefore)
        {
            throw new IOException($"保存ファイルのサイズ不一致を検知しました (リモート: {remoteSizeBefore} B / 取得: {actualSize} B): {remotePath}");
        }
        if (remoteSizeAfter >= 0 && actualSize != remoteSizeAfter)
        {
            throw new IOException($"ダウンロード後の検証でサイズ不一致を検知しました (リモート: {remoteSizeAfter} B / 取得: {actualSize} B): {remotePath}");
        }
        if (remoteSizeBefore >= 0 && remoteSizeAfter >= 0 && remoteSizeBefore != remoteSizeAfter)
        {
            throw new IOException($"ダウンロード中にリモートファイルのサイズが変化しました ({remoteSizeBefore} B -> {remoteSizeAfter} B): {remotePath}");
        }
        if (remoteModBefore > DateTime.MinValue && remoteModAfter > DateTime.MinValue && remoteModBefore != remoteModAfter)
        {
            throw new IOException($"ダウンロード中にリモートファイルの更新日時が変化しました: {remotePath}");
        }

        return (remoteSizeBefore >= 0 || remoteSizeAfter >= 0)
            ? "RemoteSizeVerified"
            : "ServerSizeUnavailable_LocalSha256Only";
    }

    public async Task<(string OutputDir, int SavedCount)> DownloadRecoveryCandidatesToLocalAsync(
        UploadJournalEntry entry,
        IReadOnlyList<RecoveryCandidateItem> candidatesToSave,
        string parentFolder,
        CancellationToken ct)
    {
        var info = _connInfo ?? throw new InvalidOperationException("サーバーに接続してください。");
        string safeEntryPart = string.IsNullOrWhiteSpace(entry.Id) ? "entry" : entry.Id[..Math.Min(8, entry.Id.Length)];
        string folderName = $"FTPDX_Recovery_{DateTime.Now:yyyyMMdd_HHmmss}_{safeEntryPart}_{Guid.NewGuid().ToString("N")[..6]}";
        string outDir = Path.GetFullPath(Path.Combine(parentFolder, folderName));
        ValidateNoReparsePointFromRoot(outDir);
        Directory.CreateDirectory(outDir);

        var invalidChars = PlatformServices.PathService.GetPortableInvalidFileNameChars();
        string rawBaseName = Path.GetFileName(entry.RemotePath.TrimEnd('/'));
        if (string.IsNullOrWhiteSpace(rawBaseName)) rawBaseName = "file";
        string safeBaseName = SanitizeWindowsSegment(rawBaseName, invalidChars);

        var usedLocal = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var exportRecords = new List<RecoveryExportFileRecord>();

        IRemoteStorageClient? client = null;
        int saved = 0;
        bool allSucceeded = false;
        try
        {
            client = CreateClient(info);
            await ConnectClientAsync(client, info, _negotiatedProfile, ct, _establishedEncryptionMode);

            var existingList = candidatesToSave
                .Where(c => c.Existence == RemoteFileExistence.Exists && !string.IsNullOrWhiteSpace(c.RemotePath))
                .ToList();

            foreach (var cand in existingList)
            {
                string exact = ValidateExactRemotePath(cand.RemotePath);
                string clientExact = ResolveClientPathOrThrow(info, exact);
                string safeKind = SanitizeWindowsSegment(cand.Kind, invalidChars);
                string boundedCandidateName = BuildBoundedFileNameWithPrefix(safeBaseName, $"{safeKind}_");
                string localPath = EnsureUniqueLocalPath(Path.Combine(outDir, boundedCandidateName), usedLocal, null, exact);
                DownloadPathOwnershipMap.ValidateNotProtectedFtpdxSafetyFilePath(localPath);
                ValidateNoReparsePointInPathHierarchy(outDir, localPath);

                string tmpLocal = BuildIndependentLocalTempPath(localPath);
                bool movedToFinal = false;
                try
                {
                    long remoteSizeBefore = await TryGetVerifiedRemoteFileSizeAsync(client, clientExact, ct);
                    ValidateExportCandidateKindBeforeDownload(remoteSizeBefore, exact);
                    DateTime remoteModBefore = DateTime.MinValue;
                    try { remoteModBefore = await client.GetModifiedTimeUtcAsync(clientExact, ct); } catch { }

                    var st = await client.DownloadFileAsync(tmpLocal, clientExact, null, ct);
                    if (st != FtpStatus.Success)
                    {
                        throw new IOException($"復旧候補ファイルのダウンロードに失敗しました ({st}): {exact}");
                    }

                    long actualSize = new FileInfo(tmpLocal).Length;
                    string actualSha256 = ComputeFileSha256Strict(tmpLocal);

                    long remoteSizeAfter = await TryGetVerifiedRemoteFileSizeAsync(client, clientExact, ct);
                    DateTime remoteModAfter = DateTime.MinValue;
                    try { remoteModAfter = await client.GetModifiedTimeUtcAsync(clientExact, ct); } catch { }

                    string integrityStatus = ValidateExportCandidateAfterDownload(
                        remoteSizeBefore, remoteSizeAfter, actualSize, remoteModBefore, remoteModAfter, exact);
                    bool matchedInspected = cand.Size >= 0 && actualSize == cand.Size;

                    ValidateNoReparsePointInPathHierarchy(outDir, localPath);
                    File.Move(tmpLocal, localPath, overwrite: false);
                    movedToFinal = true;

                    exportRecords.Add(new RecoveryExportFileRecord(
                        Kind: cand.Kind,
                        RemotePath: cand.RemotePath,
                        SavedFileName: Path.GetFileName(localPath),
                        Status: "Saved",
                        ActualSize: actualSize,
                        Sha256: actualSha256,
                        InspectedSize: cand.Size,
                        InspectedModifiedUtc: cand.ModifiedUtc > DateTime.MinValue ? cand.ModifiedUtc.ToString("O") : "",
                        Error: "",
                        IntegrityVerification: integrityStatus,
                        MatchedInspectedSize: matchedInspected));

                    try
                    {
                        WriteRecoveryExportManifestAtomic(outDir, entry.Id, info.Host, info.Port, info.User, entry.RemotePath, completedAll: false, exportRecords);
                    }
                    catch
                    {
                        exportRecords.RemoveAt(exportRecords.Count - 1);
                        TryDeleteFile(localPath);
                        movedToFinal = false;
                        throw;
                    }
                    saved++;
                }
                catch (Exception dlEx)
                {
                    TryDeleteFile(tmpLocal);
                    if (movedToFinal) TryDeleteFile(localPath);
                    exportRecords.Add(new RecoveryExportFileRecord(
                        Kind: cand.Kind,
                        RemotePath: cand.RemotePath,
                        SavedFileName: "",
                        Status: "Failed",
                        ActualSize: -1,
                        Sha256: "",
                        InspectedSize: cand.Size,
                        InspectedModifiedUtc: cand.ModifiedUtc > DateTime.MinValue ? cand.ModifiedUtc.ToString("O") : "",
                        Error: dlEx.Message));
                    try
                    {
                        WriteRecoveryExportManifestAtomic(outDir, entry.Id, info.Host, info.Port, info.User, entry.RemotePath, completedAll: false, exportRecords);
                    }
                    catch { }
                    throw;
                }
            }

            allSucceeded = true;
            WriteRecoveryExportManifestAtomic(outDir, entry.Id, info.Host, info.Port, info.User, entry.RemotePath, completedAll: true, exportRecords);
            return (outDir, saved);
        }
        finally
        {
            if (!allSucceeded && exportRecords.Count > 0)
            {
                try
                {
                    WriteRecoveryExportManifestAtomic(outDir, entry.Id, info.Host, info.Port, info.User, entry.RemotePath, completedAll: false, exportRecords);
                }
                catch { }
            }
            if (client != null) try { await client.DisposeAsync(); } catch { }
        }
    }

    /// <summary>
    /// P2-05: すべての内部一時／旧退避ファイル清掃で共通利用する「削除前存在・種類確認＋削除後不存在確認」コア。
    /// Exists の場合のみ DeleteFile を呼び出し、NotFound は削除せず true、DirectoryConflict / Unknown は削除せず false を返す。
    /// </summary>
    internal sealed class PreDeleteBackupGuardFailedException : IOException
    {
        public string RemoteOldPath { get; }
        public PreDeleteBackupGuardFailedException(string remoteOldPath)
            : base($"旧退避ファイル削除直前のローカルバックアップ整合確認に失敗しました: {remoteOldPath}")
        {
            RemoteOldPath = remoteOldPath;
        }
    }

    internal static async Task<bool> TryDeleteManagedFileStrictCoreAsync(
        Func<string, bool, CancellationToken, Task<RemoteFileExistence>> checkExistsAsync,
        Func<string, CancellationToken, Task> deleteFileAsync,
        string remotePath,
        CancellationToken ct,
        Func<bool>? verifyPreDeleteCondition = null)
    {
        if (string.IsNullOrWhiteSpace(remotePath)) return true;
        var exState = await checkExistsAsync(remotePath, true, ct);
        if (exState == RemoteFileExistence.NotFound) return true;
        if (exState != RemoteFileExistence.Exists) return false;

        // P2-02 (v1.2.5): 削除前存在確認の応答待機中にローカル控えが消失・改変された場合は
        // DeleteFileAsync を実行せず中断し、呼び出し元で再退避または旧版保護へ回す。
        if (verifyPreDeleteCondition != null && !verifyPreDeleteCondition())
        {
            throw new PreDeleteBackupGuardFailedException(remotePath);
        }

        await deleteFileAsync(remotePath, ct);
        var verifyGone = await checkExistsAsync(remotePath, true, ct);
        return verifyGone == RemoteFileExistence.NotFound;
    }

    private static async Task EnsureRemoteFileDeletedStrictAsync(
        IRemoteStorageClient client,
        string remotePath,
        string label,
        CancellationToken ct,
        bool isManagedInternalTempFile,
        Func<bool>? verifyPreDeleteCondition = null)
    {
        if (string.IsNullOrWhiteSpace(remotePath)) return;

        var exState = await CheckRemoteFileExistsThreeStateAsync(client, remotePath, ct, isManagedInternalTempFile);
        if (exState == RemoteFileExistence.DirectoryConflict)
        {
            throw new IOException($"{label} ({remotePath}) は通常ファイルではなくディレクトリのため削除を中止しました。");
        }
        if (exState == RemoteFileExistence.Unknown)
        {
            throw new IOException($"{label} ({remotePath}) の存在確認が確定できないため、復旧ジャーナルを保持して中止しました。");
        }
        if (exState == RemoteFileExistence.NotFound) return;

        if (verifyPreDeleteCondition != null && !verifyPreDeleteCondition())
        {
            throw new PreDeleteBackupGuardFailedException(remotePath);
        }

        await client.DeleteFileAsync(remotePath, ct);
        var verifyGone = await CheckRemoteFileExistsThreeStateAsync(client, remotePath, ct, isManagedInternalTempFile);
        if (verifyGone != RemoteFileExistence.NotFound)
        {
            throw new IOException($"{label} ({remotePath}) の削除完了を確認できませんでした (状態={verifyGone})。");
        }
    }

    private static async Task<bool> AnyAuxiliaryCandidatesRemainAsync(
        IRemoteStorageClient client,
        FtpConnectionInfo info,
        UploadJournalEntry entry,
        CancellationToken ct)
    {
        var auxPaths = new List<string>();
        if (!string.IsNullOrWhiteSpace(entry.OldRemotePath)) auxPaths.Add(entry.OldRemotePath);
        if (!string.IsNullOrWhiteSpace(entry.TempRemotePath)) auxPaths.Add(entry.TempRemotePath);
        if (!string.IsNullOrWhiteSpace(entry.StagedCurrentMainRemotePath)) auxPaths.Add(entry.StagedCurrentMainRemotePath);
        if (entry.StagedCurrentMainHistory != null)
        {
            auxPaths.AddRange(entry.StagedCurrentMainHistory.Where(x => !string.IsNullOrWhiteSpace(x)));
        }

        foreach (string p in auxPaths.Distinct(StringComparer.Ordinal))
        {
            if (!TryToVirtualRemotePath(info, p, out string clientPath)) return true;
            var ex = await CheckRemoteFileExistsThreeStateAsync(client, clientPath, ct, isManagedInternalTempFile: true);
            if (ex != RemoteFileExistence.NotFound) return true;
        }
        return false;
    }

    private static void ClearCandidateReferenceFromEntry(UploadJournalEntry entry, string path)
    {
        if (string.Equals(entry.OldRemotePath, path, StringComparison.Ordinal)) entry.OldRemotePath = "";
        if (string.Equals(entry.TempRemotePath, path, StringComparison.Ordinal)) entry.TempRemotePath = "";
        if (string.Equals(entry.StagedCurrentMainRemotePath, path, StringComparison.Ordinal)) entry.StagedCurrentMainRemotePath = "";
        entry.StagedCurrentMainHistory?.RemoveAll(x => string.Equals(x, path, StringComparison.Ordinal));
    }

    /// <summary>
    /// P1-01 / P1-02 / P2-04:
    /// ・所有権取得と同時に最新ジャーナルの所属・鮮度(expectedUpdatedAtUtc)・リソース一致を原子的に検証
    /// ・退避カレント自身を復元元にした場合も PreserveCurrentStagedBeforeOverwrite により復元元パスを履歴へ保全し、
    ///   切替完了・不在確認が確定するまで絶対に参照を失わない
    /// ・復元成功後も、今回退避した元の本ファイル(.ftpdxcur)を自動削除せず候補として保持する（確認画面の説明と完全一致）
    /// </summary>
    internal sealed class ManualRestoreRemoteOps
    {
        public required Func<string, bool, CancellationToken, Task<RemoteFileExistence>> CheckExistsThreeStateAsync { get; init; }
        public required Func<string, CancellationToken, Task<long>> GetVerifiedRemoteSizeAsync { get; init; }
        public required Func<string, string, CancellationToken, Task> RenameAsync { get; init; }
        public required Func<string, string, CancellationToken, Task<RollbackOutcome>> TryRollbackStagedMainAsync { get; init; }
        public required Func<UploadJournalEntry, CancellationToken, Task<bool>> AnyAuxiliaryCandidatesRemainAsync { get; init; }
        public Func<string, CancellationToken, Task>? VerifyExpectedMetadataAsync { get; init; }
    }

    public async Task ResolveRecoveryRestoreCandidateAsync(
        string entryId,
        string candidateRemotePath,
        string candidateKind,
        Action<string> log,
        CancellationToken ct,
        string? expectedUpdatedAtUtc = null,
        IReadOnlyList<ExpectedCandidateMetadata>? expectedMetadata = null)
    {
        EnsureNotReadOnlyOrThrow("手動復旧（候補の復元）");
        var info = _connInfo ?? throw new InvalidOperationException("サーバーに接続してください。");
        IRemoteStorageClient? client = null;
        try
        {
            client = CreateClient(info);
            await ConnectClientAsync(client, info, _negotiatedProfile, ct, _establishedEncryptionMode);
            var ops = new ManualRestoreRemoteOps
            {
                VerifyExpectedMetadataAsync = (rem, token) => VerifyExpectedCandidatesUnchangedAsync(client, info, rem, expectedMetadata, token),
                CheckExistsThreeStateAsync = (path, isInternal, token) =>
                    CheckRemoteFileExistsThreeStateAsync(client, ResolveClientPathOrThrow(info, path), token, isManagedInternalTempFile: isInternal),
                GetVerifiedRemoteSizeAsync = (path, token) => TryGetVerifiedRemoteFileSizeAsync(client, ResolveClientPathOrThrow(info, path), token),
                RenameAsync = (src, dst, token) => client.RenameAsync(ResolveClientPathOrThrow(info, src), ResolveClientPathOrThrow(info, dst), token, isDirectory: false),
                TryRollbackStagedMainAsync = (staged, main, _) =>
                    TryRollbackStagedOldFileAsync(client, info, _negotiatedProfile, _establishedEncryptionMode, ResolveClientPathOrThrow(info, staged), ResolveClientPathOrThrow(info, main), -1, log),
                AnyAuxiliaryCandidatesRemainAsync = (ent, token) => AnyAuxiliaryCandidatesRemainAsync(client, info, ent, token)
            };

            await ResolveRecoveryRestoreCandidateCoreAsync(
                entryId,
                _activeSessionId,
                ActiveResourceKey,
                candidateRemotePath,
                candidateKind,
                ops,
                log,
                ct,
                expectedUpdatedAtUtc);
        }
        finally
        {
            if (client != null) try { await client.DisposeAsync(); } catch { }
        }
    }

    /// <summary>
    /// P1-02: 本ファイルの存在有無にかかわらず、最初のリモート変更操作（リネーム）を実行する前に
    /// 必ず UploadJournalState.ManualRestoreStaging を永続保存する。
    /// これにより本ファイル不存在状態から候補をリネームした直後に強制終了しても、
    /// 次回起動時の自動復旧が旧状態(OldStagedPending 等)のまま残存候補を自動削除することを完全に防止する。
    /// </summary>
    internal static async Task ResolveRecoveryRestoreCandidateCoreAsync(
        string entryId,
        string activeSessionId,
        string activeResourceKey,
        string candidateRemotePath,
        string candidateKind,
        ManualRestoreRemoteOps ops,
        Action<string> log,
        CancellationToken ct,
        string? expectedUpdatedAtUtc = null)
    {
        if (string.IsNullOrWhiteSpace(candidateRemotePath))
        {
            throw new InvalidOperationException("復元元となる候補ファイルを選択してください。");
        }

        if (!UploadRecoveryJournal.TryClaimForManualResolutionStrict(
                entryId,
                activeSessionId,
                out var entry,
                out string rejectReason,
                expectedResourceKey: activeResourceKey,
                expectedUpdatedAtUtc: expectedUpdatedAtUtc,
                requiredAuxiliaryCandidates: new[] { candidateRemotePath }) || entry == null)
        {
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(rejectReason)
                ? "対象エントリの排他所有権を取得できませんでした（別プロセス実行中または既に解決済み）。"
                : rejectReason);
        }

        bool removed = false;
        try
        {
            bool isTempCandidate = string.Equals(candidateRemotePath, entry.TempRemotePath, StringComparison.Ordinal);
            if (isTempCandidate && entry.ExpectedNewSize < 0)
            {
                throw new InvalidOperationException(
                    "一時ファイルの期待サイズ(ExpectedNewSize)が未記録のため、破損ファイル昇格を防ぐ目的で復元をブロックしました。\n" +
                    "「候補をローカル保存...」からダウンロードして内容を確認してください。");
            }

            if (ops.VerifyExpectedMetadataAsync != null)
            {
                await ops.VerifyExpectedMetadataAsync(entry.RemotePath, ct);
            }

            var srcEx = await ops.CheckExistsThreeStateAsync(candidateRemotePath, true, ct);
            if (srcEx != RemoteFileExistence.Exists)
            {
                throw new IOException($"選択された復元候補 ({candidateRemotePath}) がサーバー上に確認できません (状態={srcEx})。");
            }

            if (isTempCandidate)
            {
                long tmpSz = await ops.GetVerifiedRemoteSizeAsync(candidateRemotePath, ct);
                if (tmpSz != entry.ExpectedNewSize)
                {
                    throw new IOException($"一時ファイルのサイズ({tmpSz})が期待サイズ({entry.ExpectedNewSize})と一致しないため中止しました。");
                }
            }

            var mainEx = await ops.CheckExistsThreeStateAsync(entry.RemotePath, false, ct);
            if (mainEx == RemoteFileExistence.DirectoryConflict)
            {
                throw new IOException($"現在の本ファイルパスに同名のディレクトリが存在するため、ファイルとして復元できません: {entry.RemotePath}");
            }
            if (mainEx != RemoteFileExistence.Exists && mainEx != RemoteFileExistence.NotFound)
            {
                throw new IOException($"現在の本ファイルの状態を確認できないため安全中断しました (状態={mainEx}): {entry.RemotePath}");
            }

            string stagedCurrentMain = "";
            bool currentMainStaged = false;

            if (mainEx == RemoteFileExistence.Exists)
            {
                int lastSlash = entry.RemotePath.LastIndexOf('/');
                string remoteDir = lastSlash > 0 ? entry.RemotePath[..lastSlash] : "/";
                string dirPrefix = remoteDir == "/" ? "" : remoteDir;
                stagedCurrentMain = BuildIndependentRemoteTempPath(dirPrefix, ".ftpdxcur");

                UploadRecoveryJournal.PreserveCurrentStagedBeforeOverwrite(entry, stagedCurrentMain);
                entry.State = UploadJournalState.ManualRestoreStaging;
                UploadRecoveryJournal.UpsertStrict(entry);

                await ops.RenameAsync(entry.RemotePath, stagedCurrentMain, ct);
                var verifyStaged = await ops.CheckExistsThreeStateAsync(stagedCurrentMain, true, ct);
                var verifyMainGone = await ops.CheckExistsThreeStateAsync(entry.RemotePath, false, ct);
                if (verifyStaged != RemoteFileExistence.Exists || verifyMainGone != RemoteFileExistence.NotFound)
                {
                    throw new IOException($"現在の本ファイルの安全退避を確認できませんでした (staged={verifyStaged}, main={verifyMainGone})。");
                }
                currentMainStaged = true;
            }
            else
            {
                // P2-05: 本ファイル不存在時は今回新たに退避する本ファイルがないため ManualReviewRequired を永続保存する。
                // これによりリネーム直後に強制終了しても、自動復旧が旧状態のまま他候補を自動削除することも、
                // 過去の手動復元で残存していた StagedCurrentMainRemotePath を誤って自動復元することも防止する。
                entry.State = UploadJournalState.ManualReviewRequired;
                UploadRecoveryJournal.UpsertStrict(entry);
            }

            try
            {
                await ops.RenameAsync(candidateRemotePath, entry.RemotePath, ct);
                var verifyMain = await ops.CheckExistsThreeStateAsync(entry.RemotePath, false, ct);
                var verifySrcGone = await ops.CheckExistsThreeStateAsync(candidateRemotePath, true, ct);
                if (verifyMain != RemoteFileExistence.Exists || verifySrcGone != RemoteFileExistence.NotFound)
                {
                    throw new IOException($"候補ファイル復元の最終検証に失敗しました (main={verifyMain}, src={verifySrcGone})。");
                }
            }
            catch (Exception restoreEx)
            {
                if (currentMainStaged)
                {
                    var rb = await ops.TryRollbackStagedMainAsync(stagedCurrentMain, entry.RemotePath, ct);
                    if (rb == RollbackOutcome.Restored)
                    {
                        if (string.Equals(entry.StagedCurrentMainRemotePath, stagedCurrentMain, StringComparison.Ordinal))
                        {
                            entry.StagedCurrentMainRemotePath = "";
                        }
                        entry.State = UploadJournalState.ManualReviewRequired;
                        UploadRecoveryJournal.UpsertStrict(entry);
                        log($"[手動復元ロールバック] 切替失敗のため退避した現在の本ファイルを復元しました: {entry.RemotePath}");
                    }
                }
                throw new IOException($"候補ファイル({candidateKind})の復元に失敗しました: {restoreEx.Message}", restoreEx);
            }

            ClearCandidateReferenceFromEntry(entry, candidateRemotePath);

            if (!await ops.AnyAuxiliaryCandidatesRemainAsync(entry, ct))
            {
                UploadRecoveryJournal.RemoveStrict(entry.Id);
                removed = true;
                log($"[手動復旧完了・{candidateKind}から復元] {entry.RemotePath}");
            }
            else
            {
                entry.State = UploadJournalState.ManualReviewRequired;
                entry.Note = currentMainStaged
                    ? $"{candidateKind} を本ファイルへ復元しました。元の本ファイルは {stagedCurrentMain} として安全保持されています（不要な場合は個別削除できます）。"
                    : $"{candidateKind} を本ファイルへ復元しました。残存している他の候補ファイルは自動削除せず保持しています。";
                UploadRecoveryJournal.UpsertStrict(entry);
                log($"[手動復旧・{candidateKind}復元済み（元本ファイル・他候補を安全保持）] {entry.RemotePath}");
            }
        }
        finally
        {
            if (!removed) UploadRecoveryJournal.ReleaseClaimStrict(entry.Id);
        }
    }

    public async Task ResolveRecoveryDeleteSingleCandidateAsync(
        string entryId,
        string candidateRemotePath,
        Action<string> log,
        CancellationToken ct,
        string? expectedUpdatedAtUtc = null,
        IReadOnlyList<ExpectedCandidateMetadata>? expectedMetadata = null)
    {
        EnsureNotReadOnlyOrThrow("手動復旧（補助候補の削除）");
        var info = _connInfo ?? throw new InvalidOperationException("サーバーに接続してください。");
        if (string.IsNullOrWhiteSpace(candidateRemotePath))
        {
            throw new InvalidOperationException("削除対象となる補助候補ファイルを選択してください。");
        }

        if (!UploadRecoveryJournal.TryClaimForManualResolutionStrict(
                entryId,
                _activeSessionId,
                out var entry,
                out string rejectReason,
                expectedResourceKey: ActiveResourceKey,
                expectedUpdatedAtUtc: expectedUpdatedAtUtc,
                requiredAuxiliaryCandidates: new[] { candidateRemotePath }) || entry == null)
        {
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(rejectReason)
                ? "対象エントリの排他所有権を取得できませんでした（別プロセス実行中または既に解決済み）。"
                : rejectReason);
        }

        bool removed = false;
        IRemoteStorageClient? client = null;
        try
        {
            client = CreateClient(info);
            await ConnectClientAsync(client, info, _negotiatedProfile, ct, _establishedEncryptionMode);

            await VerifyExpectedCandidatesUnchangedAsync(client, info, entry.RemotePath, expectedMetadata, ct);
            // P1-02 横断対策: 単一候補削除前に必ず手動復旧状態へ遷移させ、途中クラッシュ時の自動復旧による他候補誤削除を防止
            if (entry.State != UploadJournalState.ManualReviewRequired)
            {
                entry.State = UploadJournalState.ManualReviewRequired;
                UploadRecoveryJournal.UpsertStrict(entry);
            }
            await EnsureRemoteFileDeletedStrictAsync(client, ResolveClientPathOrThrow(info, candidateRemotePath), "選択された補助候補ファイル", ct, isManagedInternalTempFile: true);
            ClearCandidateReferenceFromEntry(entry, candidateRemotePath);

            var mainEx = await CheckRemoteFileExistsThreeStateAsync(client, ResolveClientPathOrThrow(info, entry.RemotePath), ct);
            if (mainEx == RemoteFileExistence.Exists && !await AnyAuxiliaryCandidatesRemainAsync(client, info, entry, ct))
            {
                UploadRecoveryJournal.RemoveStrict(entry.Id);
                removed = true;
                log($"[手動復旧完了・補助候補削除＆ロック解除] {candidateRemotePath}");
            }
            else
            {
                entry.State = UploadJournalState.ManualReviewRequired;
                UploadRecoveryJournal.UpsertStrict(entry);
                log($"[手動復旧・補助候補削除] {candidateRemotePath}");
            }
        }
        finally
        {
            if (client != null) try { await client.DisposeAsync(); } catch { }
            if (!removed) UploadRecoveryJournal.ReleaseClaimStrict(entry.Id);
        }
    }

    public async Task ResolveRecoveryKeepMainAsync(
        string entryId,
        IReadOnlyList<string> approvedDeletePaths,
        Action<string> log,
        CancellationToken ct,
        string? expectedUpdatedAtUtc = null,
        IReadOnlyList<ExpectedCandidateMetadata>? expectedMetadata = null)
    {
        EnsureNotReadOnlyOrThrow("手動復旧（本ファイル保持・補助削除）");
        var info = _connInfo ?? throw new InvalidOperationException("サーバーに接続してください。");
        var normalizedDeletes = approvedDeletePaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (!UploadRecoveryJournal.TryClaimForManualResolutionStrict(
                entryId,
                _activeSessionId,
                out var entry,
                out string rejectReason,
                expectedResourceKey: ActiveResourceKey,
                expectedUpdatedAtUtc: expectedUpdatedAtUtc,
                requiredAuxiliaryCandidates: normalizedDeletes) || entry == null)
        {
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(rejectReason)
                ? "対象エントリの排他所有権を取得できませんでした（別プロセス実行中または既に解決済み）。"
                : rejectReason);
        }

        bool removed = false;
        IRemoteStorageClient? client = null;
        try
        {
            client = CreateClient(info);
            await ConnectClientAsync(client, info, _negotiatedProfile, ct, _establishedEncryptionMode);

            await VerifyExpectedCandidatesUnchangedAsync(client, info, entry.RemotePath, expectedMetadata, ct);

            var mainEx = await CheckRemoteFileExistsThreeStateAsync(client, ResolveClientPathOrThrow(info, entry.RemotePath), ct);
            if (mainEx != RemoteFileExistence.Exists)
            {
                throw new IOException($"現在の本ファイルが確認できないため「本ファイル採用」を実行できません (状態={mainEx}): {entry.RemotePath}");
            }

            foreach (string delPath in normalizedDeletes)
            {
                await EnsureRemoteFileDeletedStrictAsync(client, ResolveClientPathOrThrow(info, delPath), "承認済み削除候補", ct, isManagedInternalTempFile: true);
                ClearCandidateReferenceFromEntry(entry, delPath);
            }

            if (!await AnyAuxiliaryCandidatesRemainAsync(client, info, entry, ct))
            {
                UploadRecoveryJournal.RemoveStrict(entry.Id);
                removed = true;
                log($"[手動復旧完了・本ファイル採用] {entry.RemotePath}");
            }
            else
            {
                entry.State = UploadJournalState.ManualReviewRequired;
                entry.Note = "承認済み候補を削除しましたが、未承認の補助候補がサーバー上に残っているためロックを保持しました。";
                UploadRecoveryJournal.UpsertStrict(entry);
                log($"[手動復旧・未承認候補残存のため保護継続] {entry.RemotePath}");
            }
        }
        finally
        {
            if (client != null) try { await client.DisposeAsync(); } catch { }
            if (!removed) UploadRecoveryJournal.ReleaseClaimStrict(entry.Id);
        }
    }

    public async Task ResolveRecoveryKeepAllUnlockAsync(
        string entryId,
        Action<string> log,
        CancellationToken ct,
        string? expectedUpdatedAtUtc = null,
        IReadOnlyList<ExpectedCandidateMetadata>? expectedMetadata = null)
    {
        EnsureNotReadOnlyOrThrow("手動復旧（すべて保持・ロック解除）");
        var info = _connInfo ?? throw new InvalidOperationException("サーバーに接続してください。");
        if (!UploadRecoveryJournal.TryClaimForManualResolutionStrict(
                entryId,
                _activeSessionId,
                out var entry,
                out string rejectReason,
                expectedResourceKey: ActiveResourceKey,
                expectedUpdatedAtUtc: expectedUpdatedAtUtc) || entry == null)
        {
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(rejectReason)
                ? "対象エントリの排他所有権を取得できませんでした（別プロセス実行中または既に解決済み）。"
                : rejectReason);
        }

        bool removed = false;
        IRemoteStorageClient? client = null;
        try
        {
            client = CreateClient(info);
            await ConnectClientAsync(client, info, _negotiatedProfile, ct, _establishedEncryptionMode);

            await VerifyExpectedCandidatesUnchangedAsync(client, info, entry.RemotePath, expectedMetadata, ct);

            var mainEx = await CheckRemoteFileExistsThreeStateAsync(client, ResolveClientPathOrThrow(info, entry.RemotePath), ct);
            if (mainEx != RemoteFileExistence.Exists)
            {
                throw new IOException(
                    $"「すべて保持してロック解除」は本ファイルが存在する場合のみ実行できます (本ファイル={mainEx})。");
            }

            UploadRecoveryJournal.RemoveStrict(entry.Id);
            removed = true;
            log($"[手動復旧完了・すべての既存ファイルを保持してロック解除（削除なし）] {entry.RemotePath}");
        }
        finally
        {
            if (client != null) try { await client.DisposeAsync(); } catch { }
            if (!removed) UploadRecoveryJournal.ReleaseClaimStrict(entry.Id);
        }
    }

    /// <summary>
    /// P2-07: 本ファイルおよびすべての補助候補ファイルがサーバー上で確実に NotFound であることを検証したうえで、
    /// ユーザー承認により復旧ジャーナルを終了し、再アップロード等の通常操作を許可する。
    /// 1件でも Exists または Unknown の候補がある場合はロックを解除せず IOException で安全停止する。
    /// </summary>
    public async Task ResolveRecoveryCloseWhenAllGoneAsync(
        string entryId,
        Action<string> log,
        CancellationToken ct,
        string? expectedUpdatedAtUtc = null,
        IReadOnlyList<ExpectedCandidateMetadata>? expectedMetadata = null)
    {
        EnsureNotReadOnlyOrThrow("手動復旧（対象なしクローズ）");
        var info = _connInfo ?? throw new InvalidOperationException("サーバーに接続してください。");
        IRemoteStorageClient? client = null;
        try
        {
            client = CreateClient(info);
            await ConnectClientAsync(client, info, _negotiatedProfile, ct, _establishedEncryptionMode);
            await ResolveRecoveryCloseWhenAllGoneCoreAsync(
                entryId,
                _activeSessionId,
                ActiveResourceKey,
                async (path, isInternal, token) => await CheckRemoteFileExistsThreeStateAsync(client, ResolveClientPathOrThrow(info, path), token, isManagedInternalTempFile: isInternal),
                log,
                ct,
                expectedUpdatedAtUtc);
        }
        finally
        {
            if (client != null) try { await client.DisposeAsync(); } catch { }
        }
    }

    internal static async Task ResolveRecoveryCloseWhenAllGoneCoreAsync(
        string entryId,
        string activeSessionId,
        string activeResourceKey,
        Func<string, bool, CancellationToken, Task<RemoteFileExistence>> checkExistsThreeStateAsync,
        Action<string> log,
        CancellationToken ct,
        string? expectedUpdatedAtUtc = null)
    {
        if (!UploadRecoveryJournal.TryClaimForManualResolutionStrict(
                entryId,
                activeSessionId,
                out var entry,
                out string rejectReason,
                expectedResourceKey: activeResourceKey,
                expectedUpdatedAtUtc: expectedUpdatedAtUtc) || entry == null)
        {
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(rejectReason)
                ? "対象エントリの排他所有権を取得できませんでした（別プロセス実行中または既に解決済み）。"
                : rejectReason);
        }

        bool removed = false;
        try
        {
            var mainEx = await checkExistsThreeStateAsync(entry.RemotePath, false, ct);
            if (mainEx != RemoteFileExistence.NotFound)
            {
                throw new IOException(
                    $"本ファイルが存在するまたは確認不能のため「復旧対象なし・ロック解除」を実行できません (状態={mainEx}): {entry.RemotePath}");
            }

            var auxPaths = new List<string>();
            if (!string.IsNullOrWhiteSpace(entry.OldRemotePath)) auxPaths.Add(entry.OldRemotePath);
            if (!string.IsNullOrWhiteSpace(entry.TempRemotePath)) auxPaths.Add(entry.TempRemotePath);
            if (!string.IsNullOrWhiteSpace(entry.StagedCurrentMainRemotePath)) auxPaths.Add(entry.StagedCurrentMainRemotePath);
            if (entry.StagedCurrentMainHistory != null)
            {
                auxPaths.AddRange(entry.StagedCurrentMainHistory.Where(x => !string.IsNullOrWhiteSpace(x)));
            }

            foreach (string aux in auxPaths.Distinct(StringComparer.Ordinal))
            {
                var auxEx = await checkExistsThreeStateAsync(aux, true, ct);
                if (auxEx != RemoteFileExistence.NotFound)
                {
                    throw new IOException(
                        $"補助候補ファイルが存在するまたは確認不能のためロックを解除できません (状態={auxEx}): {aux}");
                }
            }

            UploadRecoveryJournal.RemoveStrict(entry.Id);
            removed = true;
            log($"[手動復旧完了・全候補不存在を確認してロック解除] {entry.RemotePath}");
        }
        finally
        {
            if (!removed) UploadRecoveryJournal.ReleaseClaimStrict(entry.Id);
        }
    }

    /// <summary>
    /// P1-07 / P2-14: 改名・削除とアップロードを同一のプロセス間ジャーナル排他で保護する。
    /// 本ファイル・一時ファイル・退避ファイルおよびそれらを含む親ディレクトリへの操作を一括ブロック。
    /// </summary>
    public async Task RenameAsync(string oldRemotePath, string newRemotePath, CancellationToken ct, bool isDirectory = true)
    {
        EnsureNotReadOnlyOrThrow("名前変更");
        var info = _connInfo ?? throw new InvalidOperationException("サーバーに接続してください。");
        string oldExact = ValidateExactRemotePath(oldRemotePath);
        string newExact = ValidateExactRemotePath(newRemotePath);

        var opLock = new UploadJournalEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            ResourceKey = BuildResourceKey(info),
            SiteKey = BuildSiteKey(info),
            Host = info.Host,
            Port = info.Port,
            User = info.User,
            RemotePath = ToCanonicalRemotePath(info, oldExact),
            SecondaryRemotePath = ToCanonicalRemotePath(info, newExact),
            RemotePathIsDirectory = isDirectory,
            OwnerSessionId = _activeSessionId,
            State = UploadJournalState.PathOperationLock
        };

        UploadRecoveryJournal.RegisterNewStrict(opLock);
        try
        {
            await ExecuteBrowseMutationLockedAsync<bool>(async (_, reconnect) =>
            {
                await FtpSafeMutationExecutor.ExecuteRenameWithVerificationAsync(
                    oldExact,
                    newExact,
                    (p, token) => CheckRemoteItemExistsThreeStateAsync(_browseClient!, p, token),
                    token => _browseClient!.RenameAsync(oldExact, newExact, token, isDirectory: isDirectory),
                    reconnect,
                    IsFtpProtocolRejection,
                    ct);
                return true;
            }, ct);
        }
        finally
        {
            try { UploadRecoveryJournal.RemoveStrict(opLock.Id); } catch { UploadRecoveryJournal.UnmarkActiveInProcess(opLock.Id); }
        }
    }

    public async Task DeleteItemAsync(string remotePath, bool isDirectory, CancellationToken ct)
    {
        EnsureNotReadOnlyOrThrow("削除");
        var info = _connInfo ?? throw new InvalidOperationException("サーバーに接続してください。");
        string exact = ValidateExactRemotePath(remotePath);

        var opLock = new UploadJournalEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            ResourceKey = BuildResourceKey(info),
            SiteKey = BuildSiteKey(info),
            Host = info.Host,
            Port = info.Port,
            User = info.User,
            RemotePath = ToCanonicalRemotePath(info, exact),
            RemotePathIsDirectory = isDirectory,
            OwnerSessionId = _activeSessionId,
            State = UploadJournalState.PathOperationLock
        };

        UploadRecoveryJournal.RegisterNewStrict(opLock);
        try
        {
            await ExecuteBrowseMutationLockedAsync<bool>(async (_, reconnect) =>
            {
                await FtpSafeMutationExecutor.ExecuteDeleteOnceWithVerificationAsync(
                    exact,
                    async token =>
                    {
                        if (isDirectory) await _browseClient!.DeleteDirectoryAsync(exact, token);
                        else await _browseClient!.DeleteFileAsync(exact, token);
                    },
                    reconnect,
                    (p, token) => CheckRemoteItemExistsThreeStateAsync(_browseClient!, p, token),
                    IsFtpProtocolRejection,
                    ct);
                return true;
            }, ct);
        }
        finally
        {
            try { UploadRecoveryJournal.RemoveStrict(opLock.Id); } catch { UploadRecoveryJournal.UnmarkActiveInProcess(opLock.Id); }
        }
    }

    /// <summary>
    /// v1.1.27: サーバー上のファイル・フォルダのパーミッション (000〜777) を変更する（FTP/FTPS の SITE CHMOD および SFTP 対応）。
    /// 再帰適用時はシンボリックリンク先へ絶対に辿らず、循環パスを防止したうえで安全に適用する。
    /// </summary>
    /// <summary>
    /// P2-03 (v1.2.1): 単一選択時の属性不明項目（MLSD で 0000 が欠落したフォルダ等）に対し、
    /// ダイアログ表示前にサーバーから最新の UNIX パーミッションを 1 回だけ個別照会する。
    /// </summary>
    public async Task<RemotePermissions?> TryGetLivePermissionsAsync(string remotePath, bool? expectedIsDirectory, CancellationToken ct)
    {
        if (_connInfo == null) return null;
        string exact;
        try { exact = ValidateExactRemotePath(remotePath); }
        catch { return null; }
        if (exact == "/") return null;

        try
        {
            return await ExecuteBrowseReadWithAutoReconnectAsync(
                async c =>
                {
                    if (!c.SupportsChmod) return (RemotePermissions?)null;
                    return await c.TryGetLivePermissionsAsync(exact, expectedIsDirectory, ct);
                },
                ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// P2-03 (v1.2.5): CHMOD の 1 回目送信が 421 / 通信切断等の結果不確定エラーで失敗し、
    /// 再接続後の 2 回目再試行が 550 等で拒否された場合に、1 回目がサーバー適用済みの可能性を失わないための例外。
    /// </summary>
    internal sealed class RemoteChmodPriorAttemptUncertainException : IOException
    {
        public string RemotePath { get; }
        public string FirstAttemptError { get; }

        public RemoteChmodPriorAttemptUncertainException(string remotePath, string firstAttemptError, Exception retryException)
            : base($"1 回目の要求が通信異常 ({firstAttemptError}) で終了し、再試行も失敗しました ({retryException.Message})", retryException)
        {
            RemotePath = remotePath;
            FirstAttemptError = firstAttemptError;
        }
    }

    public async Task<RemoteChmodResult> ChangePermissionsAsync(
        IReadOnlyList<RemoteSelectionTarget> targets,
        int decimalOctalMode,
        bool recursive,
        bool applyToFiles,
        bool applyToDirectories,
        Action<string> log,
        CancellationToken ct,
        bool applySpecialBits = false)
    {
        EnsureNotReadOnlyOrThrow("パーミッション変更");
        if (_connInfo == null) throw new InvalidOperationException("サーバーに接続してください。");
        if (!RemotePermissionHelper.TryFromDecimalOctal(decimalOctalMode, out var perms))
        {
            throw new ArgumentOutOfRangeException(nameof(decimalOctalMode), "パーミッションは 000〜777（または特殊権限付き 0000〜7777）の有効な 8 進数で指定してください。");
        }
        if (targets == null || targets.Count == 0)
        {
            return new RemoteChmodResult(0, 0, 0, new List<string>());
        }

        return await ExecuteBrowseMutationLockedAsync(async (_, reconnect) =>
        {
            if (_browseClient == null || !_browseClient.SupportsChmod)
            {
                throw new NotSupportedException("現在の接続プロトコル（WebDAV / Amazon S3 等）は UNIX パーミッション変更 (CHMOD) に対応していません。");
            }

            // P2-03 (v1.1.32) / P2-04 (v1.1.31): 同一 CHMOD 操作内での親・祖先ディレクトリ一覧キャッシュを管理し、
            // 再接続でクライアントが作り直された場合も旧キャッシュを破棄して新クライアント上で必ずキャッシュを再開する。
            IDisposable? chmodScope = _browseClient.BeginChmodOperationScope();
            async Task ReconnectAndRenewChmodScopeAsync(CancellationToken token)
            {
                try { chmodScope?.Dispose(); } catch { }
                chmodScope = null;
                await reconnect(token);
                if (_browseClient != null)
                {
                    chmodScope = _browseClient.BeginChmodOperationScope();
                }
            }

            var warnings = new List<string>();
            void AddWarning(string msg)
            {
                if (!string.IsNullOrWhiteSpace(msg) && !warnings.Contains(msg, StringComparer.Ordinal))
                {
                    warnings.Add(msg);
                    log?.Invoke($"[CHMOD Warning] {msg}");
                }
            }

            try
            {
                return await ChangePermissionsCoreAsync(
                    targets,
                    perms.DecimalOctalMode,
                    recursive,
                    applyToFiles,
                    applyToDirectories,
                    listDirectoryAsync: async (dirPath, token) =>
                    {
                        try
                        {
                            // P2-02 (v1.1.35): 再帰走査で隠しファイル・隠しフォルダを取りこぼさないよう全件列挙 (MLSD / LIST -a) を使用
                            return await _browseClient!.GetListingForRecursiveChmodAsync(dirPath, AddWarning, token);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex) when (!IsFtpProtocolRejection(ex))
                        {
                            await ReconnectAndRenewChmodScopeAsync(token);
                            return await _browseClient!.GetListingForRecursiveChmodAsync(dirPath, AddWarning, token);
                        }
                    },
                    setPermissionsWithKindAsync: async (remotePath, isDir, mode, knownSpecial, token) =>
                    {
                        try
                        {
                            await _browseClient!.SetPermissionsAsync(remotePath, mode, applySpecialBits, token, knownSpecial, targetIsDirectory: isDir);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (RemoteSymlinkSkippedException)
                        {
                            throw;
                        }
                        catch (InvalidOperationException)
                        {
                            throw;
                        }
                        catch (Exception ex) when (!IsFtpProtocolRejection(ex) && ex is not NotSupportedException)
                        {
                            await ReconnectAndRenewChmodScopeAsync(token);
                            try
                            {
                                await _browseClient!.SetPermissionsAsync(remotePath, mode, applySpecialBits, token, knownSpecial, targetIsDirectory: isDir);
                            }
                            catch (OperationCanceledException) when (token.IsCancellationRequested)
                            {
                                throw;
                            }
                            catch (Exception retryEx)
                            {
                                // P2-03 (v1.2.5): 1 回目が 421/切断等の結果不確定だった事実を保持し、
                                // 2 回目が 550 拒否されても呼び出し元で必ず実属性確認・復元／未確認計上を行う。
                                throw new RemoteChmodPriorAttemptUncertainException(remotePath, ex.Message, retryEx);
                            }
                        }
                    },
                    log,
                    ct,
                    checkIsSymlinkAsync: async (remotePath, token) =>
                    {
                        try
                        {
                            return await _browseClient!.IsSymbolicLinkAsync(remotePath, token);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex) when (!IsFtpProtocolRejection(ex))
                        {
                            await ReconnectAndRenewChmodScopeAsync(token);
                            return await _browseClient!.IsSymbolicLinkAsync(remotePath, token);
                        }
                    },
                    applySpecialBits: applySpecialBits,
                    warnings: warnings,
                    probeLivePermissionsAsync: async (remotePath, expectedIsDir, token) =>
                    {
                        try
                        {
                            return await _browseClient!.TryGetLivePermissionsAsync(remotePath, expectedIsDir, token);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex) when (!IsFtpProtocolRejection(ex))
                        {
                            await ReconnectAndRenewChmodScopeAsync(token);
                            return await _browseClient!.TryGetLivePermissionsAsync(remotePath, expectedIsDir, token);
                        }
                    });
            }
            finally
            {
                try { chmodScope?.Dispose(); } catch { }
            }
        }, ct);
    }

    internal static Task<RemoteChmodResult> ChangePermissionsCoreAsync(
        IReadOnlyList<RemoteSelectionTarget> targets,
        int decimalOctalMode,
        bool recursive,
        bool applyToFiles,
        bool applyToDirectories,
        Func<string, CancellationToken, Task<FtpListItem[]>> listDirectoryAsync,
        Func<string, int, CancellationToken, Task> setPermissionsAsync,
        Action<string>? log,
        CancellationToken ct,
        Func<string, CancellationToken, Task<bool>>? checkIsSymlinkAsync = null,
        bool applySpecialBits = false)
        => ChangePermissionsCoreAsync(
            targets,
            decimalOctalMode,
            recursive,
            applyToFiles,
            applyToDirectories,
            listDirectoryAsync,
            (path, mode, _, token) => setPermissionsAsync(path, mode, token),
            log,
            ct,
            checkIsSymlinkAsync,
            applySpecialBits);

    /// <summary>
    /// v1.1.27 / v1.1.29 (P2-03, P2-04, P2-05):
    /// ・P2-03: 再帰ディレクトリ CHMOD は「子要素をすべて処理してから親ディレクトリを変更する」後順 (post-order) を徹底し、
    ///   000 や 644 等の探索権限を落とすモードでも配下の更新を取りこぼさない。また列挙失敗時は未処理エラーとして明示記録する。
    /// ・P2-04: 直接選択・再帰走査のいずれでもシンボリックリンク (IsSymlink / FtpObjectType.Link / 適用直前チェック) を確実に除外する。
    /// ・P2-05: 特殊権限 (SetUID/SetGID/Sticky) を明示変更しない場合は各対象の既存特殊ビットを保持する。
    /// </summary>
    internal static Task<RemoteChmodResult> ChangePermissionsCoreAsync(
        IReadOnlyList<RemoteSelectionTarget> targets,
        int decimalOctalMode,
        bool recursive,
        bool applyToFiles,
        bool applyToDirectories,
        Func<string, CancellationToken, Task<FtpListItem[]>> listDirectoryAsync,
        Func<string, int, int?, CancellationToken, Task> setPermissionsAsync,
        Action<string>? log,
        CancellationToken ct,
        Func<string, CancellationToken, Task<bool>>? checkIsSymlinkAsync = null,
        bool applySpecialBits = false)
        => ChangePermissionsCoreAsync(
            targets,
            decimalOctalMode,
            recursive,
            applyToFiles,
            applyToDirectories,
            listDirectoryAsync,
            (path, _, mode, knownSpecial, token) => setPermissionsAsync(path, mode, knownSpecial, token),
            log,
            ct,
            checkIsSymlinkAsync,
            applySpecialBits);

    /// <summary>
    /// P3-01 (v1.1.35): 指定インデックス以降のトップレベル対象について、適用範囲に沿った
    /// 「確認済み未処理件数」と「未走査フォルダ数」を算出する（Core 内部および UI の早期中断フォールバックで共通利用）。
    /// </summary>
    public static (int ConfirmedUnprocessed, int UnscannedDirs) ComputeCanceledTopTargetCounts(
        IReadOnlyList<RemoteSelectionTarget> targets,
        bool recursive,
        bool applyToFiles,
        bool applyToDirectories,
        int fromIndex = 0)
    {
        int confirmed = 0;
        int unscanned = 0;
        for (int i = Math.Max(0, fromIndex); i < targets.Count; i++)
        {
            var remT = targets[i];
            if (remT.IsSymlink) continue;
            if (!recursive)
            {
                confirmed++;
            }
            else if (remT.IsDirectory)
            {
                if (applyToDirectories) confirmed++;
                if (applyToDirectories || applyToFiles) unscanned++;
            }
            else if (applyToFiles)
            {
                confirmed++;
            }
        }
        return (confirmed, unscanned);
    }

    internal static async Task<RemoteChmodResult> ChangePermissionsCoreAsync(
        IReadOnlyList<RemoteSelectionTarget> targets,
        int decimalOctalMode,
        bool recursive,
        bool applyToFiles,
        bool applyToDirectories,
        Func<string, CancellationToken, Task<FtpListItem[]>> listDirectoryAsync,
        Func<string, bool, int, int?, CancellationToken, Task> setPermissionsWithKindAsync,
        Action<string>? log,
        CancellationToken ct,
        Func<string, CancellationToken, Task<bool>>? checkIsSymlinkAsync = null,
        bool applySpecialBits = false,
        List<string>? warnings = null,
        Func<string, bool?, CancellationToken, Task<RemotePermissions?>>? probeLivePermissionsAsync = null)
    {
        if (!RemotePermissionHelper.TryFromDecimalOctal(decimalOctalMode, out var perms))
        {
            throw new ArgumentOutOfRangeException(nameof(decimalOctalMode), "パーミッションは 000〜777（または特殊権限付き 0000〜7777）の有効な 8 進数で指定してください。");
        }

        int succeeded = 0;
        int failed = 0;
        int skippedSymlinks = 0;
        bool isCanceled = false;
        int unprocessedCount = 0;
        int unscannedDirectoryCount = 0;
        int uncertainCount = 0;
        var uncertainPaths = new List<string>();
        var errors = new List<string>();
        var appliedPaths = new HashSet<string>(StringComparer.Ordinal);
        var visitedDirs = new HashSet<string>(StringComparer.Ordinal);
        // P2-01 / P2-02 (v1.2.1 / v1.2.2): 一時解除した親フォルダ（応答待ち中断を含む）を最終確定まで個別追跡し、
        // 中断・最終適用拒否・再列挙失敗のすべてで子→親の逆順に安全復元・検証する。
        var activeTempUnlocks = new List<(string Dir, RemotePermissions OriginalPerms, RemotePermissions TempPerms, bool FromUncertainDispatch)>();

        void MarkUncertainPathOnce(string path)
        {
            if (!uncertainPaths.Contains(path, StringComparer.Ordinal))
            {
                uncertainPaths.Add(path);
                uncertainCount++;
            }
        }

        void MarkTempUnlockFinalized(string dirPath)
        {
            for (int idx = activeTempUnlocks.Count - 1; idx >= 0; idx--)
            {
                if (string.Equals(activeTempUnlocks[idx].Dir, dirPath, StringComparison.Ordinal))
                {
                    activeTempUnlocks.RemoveAt(idx);
                }
            }
        }

        async Task<(bool RestoredOk, string StatusNote)> RestoreTempUnlockEntryAsync(
            string dirPath,
            RemotePermissions originalPerms,
            RemotePermissions tempPerms,
            bool fromUncertainDispatch)
        {
            try
            {
                if (probeLivePermissionsAsync != null)
                {
                    RemotePermissions? currentLive = await probeLivePermissionsAsync(dirPath, true, CancellationToken.None);
                    if (!currentLive.HasValue)
                    {
                        string msg = $"{dirPath}: 一時変更した権限 ({tempPerms.FormatDisplay()}) の現在状態を確認できなかったため、元の権限 ({originalPerms.FormatDisplay()}) への復元を確定できませんでした。一覧を再読込して確認してください。";
                        errors.Add(msg);
                        MarkUncertainPathOnce(dirPath);
                        log?.Invoke($"[CHMOD Restore Unverified] {msg}");
                        return (false, "（一時権限の現在値を確認できず復元未確定）");
                    }
                    if (currentLive.Value == originalPerms)
                    {
                        return (true, $"（元の権限 {originalPerms.BasicOctalText} を確認済み）");
                    }
                    if (currentLive.Value != tempPerms)
                    {
                        // 最終適用の中断で既に目標値が適用済みだった場合、または他処理が変更した場合は上書きしない
                        var expectedFinal = RemotePermissionHelper.ResolveEffectivePermissions(perms, originalPerms.Special, applySpecialBits);
                        if (currentLive.Value == expectedFinal && uncertainPaths.Contains(dirPath, StringComparer.Ordinal))
                        {
                            log?.Invoke($"[CHMOD Final Already Applied] 応答未確認だった親フォルダは既に目標権限 ({expectedFinal.FormatDisplay()}) が適用済みのため復元しません: {dirPath}");
                            return (true, $"（目標権限 {expectedFinal.BasicOctalText} 適用済み）");
                        }
                        string msg = $"{dirPath}: 一時変更後に別の権限 ({currentLive.Value.FormatDisplay()}) へ変更されていたため、元の権限 ({originalPerms.FormatDisplay()}) による上書き復元を見送りました。";
                        errors.Add(msg);
                        if (fromUncertainDispatch) MarkUncertainPathOnce(dirPath);
                        log?.Invoke($"[CHMOD Restore Conflict] {msg}");
                        return (false, $"（他処理により {currentLive.Value.BasicOctalText} へ変更済みのため上書き見送り）");
                    }
                }
                else if (fromUncertainDispatch)
                {
                    // 実属性プローブ手段がない環境で応答待ち中断された場合は、無確認上書きせず結果未確認として明示報告する
                    string msg = $"{dirPath}: 一時解除要求 ({tempPerms.FormatDisplay()}) の応答待ち中に中断されたため、現在の権限を確認できませんでした。一覧を再読込して確認してください。";
                    errors.Add(msg);
                    MarkUncertainPathOnce(dirPath);
                    log?.Invoke($"[CHMOD Temp Unlock Uncertain] {msg}");
                    return (false, "（一時解除の応答待ち中断により状態未確認）");
                }

                await setPermissionsWithKindAsync(dirPath, true, originalPerms.DecimalOctalMode, originalPerms.Special, CancellationToken.None);

                if (probeLivePermissionsAsync != null)
                {
                    RemotePermissions? verifiedAfter = await probeLivePermissionsAsync(dirPath, true, CancellationToken.None);
                    if (!verifiedAfter.HasValue || verifiedAfter.Value != originalPerms)
                    {
                        string actualDesc = verifiedAfter.HasValue ? verifiedAfter.Value.FormatDisplay() : "確認不能";
                        string msg = $"{dirPath}: 一時変更した権限を元の権限 ({originalPerms.FormatDisplay()}) へ復元しましたが、復元後の確認結果が一致しませんでした（現在: {actualDesc}）。";
                        errors.Add(msg);
                        MarkUncertainPathOnce(dirPath);
                        log?.Invoke($"[CHMOD Restore Verify Mismatch] {msg}");
                        return (false, $"（復元後の確認不一致: 現在 {actualDesc}）");
                    }
                }

                log?.Invoke($"[CHMOD Temp Unlock Restored] 一時解除した親フォルダを元の権限 ({originalPerms.FormatDisplay()}) へ復元しました: {dirPath}");
                return (true, $"（元の権限 {originalPerms.BasicOctalText} へ復元済み）");
            }
            catch (Exception restoreEx)
            {
                string msg = $"{dirPath}: 一時変更した権限 ({tempPerms.FormatDisplay()}) を元の権限 ({originalPerms.FormatDisplay()}) へ戻せませんでした: {restoreEx.Message}";
                errors.Add(msg);
                MarkUncertainPathOnce(dirPath);
                log?.Invoke($"[CHMOD Restore Error] {msg}");
                return (false, $"（元の権限 {originalPerms.BasicOctalText} への復元に失敗: {restoreEx.Message}）");
            }
        }

        async Task<string> RestoreSingleTempUnlockIfActiveAsync(string dirPath)
        {
            for (int idx = activeTempUnlocks.Count - 1; idx >= 0; idx--)
            {
                if (string.Equals(activeTempUnlocks[idx].Dir, dirPath, StringComparison.Ordinal))
                {
                    var entry = activeTempUnlocks[idx];
                    activeTempUnlocks.RemoveAt(idx);
                    var (_, note) = await RestoreTempUnlockEntryAsync(entry.Dir, entry.OriginalPerms, entry.TempPerms, entry.FromUncertainDispatch);
                    return note;
                }
            }
            return "";
        }

        async Task RestoreAllRemainingTempUnlocksChildToParentAsync()
        {
            for (int idx = activeTempUnlocks.Count - 1; idx >= 0; idx--)
            {
                var entry = activeTempUnlocks[idx];
                activeTempUnlocks.RemoveAt(idx);
                await RestoreTempUnlockEntryAsync(entry.Dir, entry.OriginalPerms, entry.TempPerms, entry.FromUncertainDispatch);
            }
        }

        async Task<bool> ApplySingleAsync(string path, bool isDir, int? knownSpecialBits, bool verifySymlinkBeforeApply, bool bypassScopeFilter = false)
        {
            if (!bypassScopeFilter)
            {
                if (isDir && !applyToDirectories) return true;
                if (!isDir && !applyToFiles) return true;
            }
            if (!appliedPaths.Add(path)) return true;

            try
            {
                ct.ThrowIfCancellationRequested();

                // P2-04 (v1.1.29): 適用直前にシンボリックリンクでないことを再確認（SFTP OpenSSH のリンク先誤変更を防止）
                if (verifySymlinkBeforeApply && checkIsSymlinkAsync != null && await checkIsSymlinkAsync(path, ct))
                {
                    skippedSymlinks++;
                    log?.Invoke($"[CHMOD Skip Symlink] {path}");
                    return false;
                }

                ct.ThrowIfCancellationRequested();
                try
                {
                    await setPermissionsWithKindAsync(path, isDir, perms.DecimalOctalMode, knownSpecialBits, ct);
                }
                catch (RemoteChmodCanceledBeforeDispatchException)
                {
                    // 送信前のプローブ／検証中に中断されたため「未処理」扱い（結果未確認には入れない）
                    appliedPaths.Remove(path);
                    throw;
                }
                catch (RemoteChmodDispatchUncertainException uncertainEx)
                {
                    uncertainCount++;
                    uncertainPaths.Add(uncertainEx.RemotePath);
                    log?.Invoke($"[CHMOD Uncertain] 応答確認前に中断されたため適用結果が未確認です: {uncertainEx.RemotePath}");
                    throw;
                }
                catch (OperationCanceledException oce) when (ct.IsCancellationRequested)
                {
                    // setPermissionsAsync 呼び出し後の中断は送信済み・応答未確認の可能性があるため結果未確認へ分類
                    uncertainCount++;
                    uncertainPaths.Add(path);
                    log?.Invoke($"[CHMOD Uncertain] 応答確認前に中断されたため適用結果が未確認です: {path}");
                    throw new RemoteChmodDispatchUncertainException(path, oce);
                }

                succeeded++;
                string displayMode = applySpecialBits ? perms.FourDigitOctalText : perms.BasicOctalText;
                log?.Invoke($"[CHMOD] {displayMode} -> {path}");
                return true;
            }
            catch (RemoteSymlinkSkippedException)
            {
                skippedSymlinks++;
                log?.Invoke($"[CHMOD Skip Symlink] {path}");
                return false;
            }
            catch (RemoteChmodDispatchUncertainException)
            {
                throw;
            }
            catch (RemoteChmodCanceledBeforeDispatchException)
            {
                throw;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                appliedPaths.Remove(path);
                throw;
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add($"{path}: {ex.Message}");
                log?.Invoke($"[CHMOD Error] {path}: {ex.Message}");
                return false;
            }
        }

        (int ConfirmedUnprocessed, int UnscannedDirs) CountRemainingTopTargets(int fromIndex)
            => ComputeCanceledTopTargetCounts(targets, recursive, applyToFiles, applyToDirectories, fromIndex);

        async Task ProcessDirectoryPostOrderAsync(string rootDir, int? rootKnownSpecialBits, int? rootKnownBasicMode)
        {
            // 明示スタックによる非再帰後順走査 (expanded == false: 列挙前, expanded == true: 配下処理済み・自身の適用待ち)
            var stack = new Stack<(string Dir, int? KnownSpecialBits, int? KnownBasicMode, bool Expanded)>();
            if (!visitedDirs.Add(rootDir)) return;
            stack.Push((rootDir, rootKnownSpecialBits, rootKnownBasicMode, false));

            // P3-02 (v1.1.34): 確認済みの未処理適用対象 (ConfirmedUnprocessed) と未走査フォルダ数 (UnscannedDirs) を厳密分離する
            (int ConfirmedUnprocessed, int UnscannedDirs) CountRemainingStackWork()
            {
                int confirmed = 0;
                int unscanned = 0;
                foreach (var entry in stack)
                {
                    if (entry.Expanded)
                    {
                        if (applyToDirectories && !appliedPaths.Contains(entry.Dir)) confirmed++;
                    }
                    else
                    {
                        if (applyToDirectories && !appliedPaths.Contains(entry.Dir)) confirmed++;
                        if (applyToDirectories || applyToFiles) unscanned++;
                    }
                }
                return (confirmed, unscanned);
            }

            void AddRemainingWork(int extraConfirmed, int extraUnscanned)
            {
                var (stConf, stUnsc) = CountRemainingStackWork();
                unprocessedCount += stConf + extraConfirmed;
                unscannedDirectoryCount += stUnsc + extraUnscanned;
            }

            while (stack.Count > 0)
            {
                if (ct.IsCancellationRequested)
                {
                    AddRemainingWork(0, 0);
                    throw new RemoteChmodCanceledBeforeDispatchException(stack.Peek().Dir);
                }

                var (dir, dirKnownSpecial, dirKnownMode, expanded) = stack.Pop();

                if (expanded)
                {
                    if (!applyToDirectories) continue;
                    try
                    {
                        bool finalApplied = await ApplySingleAsync(dir, isDir: true, dirKnownSpecial, verifySymlinkBeforeApply: false);
                        if (finalApplied)
                        {
                            // 最終値の適用が確定したため一時解除の追跡を解除
                            MarkTempUnlockFinalized(dir);
                        }
                        else
                        {
                            // P2-01 (v1.2.1): 最終値の適用がサーバーに拒否・失敗した場合は一時解除した権限を元へ戻す
                            await RestoreSingleTempUnlockIfActiveAsync(dir);
                        }
                    }
                    catch (RemoteChmodDispatchUncertainException)
                    {
                        AddRemainingWork(0, 0);
                        throw;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        AddRemainingWork(appliedPaths.Contains(dir) ? 0 : 1, 0);
                        throw;
                    }
                    continue;
                }

                // P2-01 (v1.1.30): 再帰でサブディレクトリへ降りる直前にもリンクでないことを再確認（一覧取得後の差し替えを防止）
                if (!string.Equals(dir, rootDir, StringComparison.Ordinal) && checkIsSymlinkAsync != null)
                {
                    try
                    {
                        if (await checkIsSymlinkAsync(dir, ct))
                        {
                            skippedSymlinks++;
                            log?.Invoke($"[CHMOD Skip Symlink] {dir}");
                            continue;
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        int selfConf = (applyToDirectories && !appliedPaths.Contains(dir)) ? 1 : 0;
                        int selfUnsc = (applyToDirectories || applyToFiles) ? 1 : 0;
                        AddRemainingWork(selfConf, selfUnsc);
                        throw;
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        errors.Add($"{dir} (種別確認失敗): {ex.Message}");
                        log?.Invoke($"[CHMOD Link Check Error] {dir}: {ex.Message}");
                        continue;
                    }
                }

                FtpListItem[] children;
                try
                {
                    children = await listDirectoryAsync(dir, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    int selfConf = (applyToDirectories && !appliedPaths.Contains(dir)) ? 1 : 0;
                    int selfUnsc = (applyToDirectories || applyToFiles) ? 1 : 0;
                    AddRemainingWork(selfConf, selfUnsc);
                    throw;
                }
                catch (Exception listEx)
                {
                    bool isPermDenied = IsDirectoryListingPermissionDenied(listEx);
                    bool eligibleForUnlockCheck =
                        isPermDenied &&
                        applyToDirectories &&
                        (perms.Owner & 5) == 5 &&
                        !appliedPaths.Contains(dir);

                    RemotePermissions? verifiedOriginalPerms = null;
                    string? unlockSkipReason = null;

                    if (eligibleForUnlockCheck)
                    {
                        if (probeLivePermissionsAsync != null)
                        {
                            // P2-02 (v1.2.1): 一時変更が必要になった対象のみ直前の実属性（特殊ビット含む）をサーバーから直接取得する
                            RemotePermissions? livePerms;
                            try
                            {
                                livePerms = await probeLivePermissionsAsync(dir, true, ct);
                            }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested)
                            {
                                AddRemainingWork(appliedPaths.Contains(dir) ? 0 : 1, (applyToDirectories || applyToFiles) ? 1 : 0);
                                throw;
                            }
                            catch
                            {
                                livePerms = null;
                            }

                            if (!livePerms.HasValue)
                            {
                                unlockSkipReason = "操作直前の実属性を確認できないため一時解除を保留しました（一覧を再読込してください）";
                            }
                            else if ((livePerms.Value.Owner & 5) == 5)
                            {
                                // 既に所有者 r+x を持っている場合は一時解除の対象外
                                unlockSkipReason = null;
                            }
                            else
                            {
                                int liveBasic = livePerms.Value.Owner * 100 + livePerms.Value.Group * 10 + livePerms.Value.Others;
                                bool basicConflict = dirKnownMode.HasValue && (dirKnownMode.Value % 1000) != liveBasic;
                                bool specialConflict = dirKnownSpecial.HasValue && dirKnownSpecial.Value != livePerms.Value.Special;
                                if (basicConflict || specialConflict)
                                {
                                    // P2-02 (v1.2.1): 選択当時の値と操作直前の実体が異なる場合は競合とみなし、一時変更も復元上書きも行わない
                                    string shownOld = dirKnownMode.HasValue
                                        ? $"{(dirKnownSpecial ?? 0)}{(dirKnownMode.Value % 1000):D3}"
                                        : "不明";
                                    unlockSkipReason = $"操作直前に属性が変更されているため一時解除を保留しました（一覧取得時: {shownOld} / 現在: {livePerms.Value.FourDigitOctalText}）。一覧を再読込して確認してください";
                                }
                                else
                                {
                                    verifiedOriginalPerms = livePerms.Value;
                                }
                            }
                        }
                        else if (dirKnownMode.HasValue && (((dirKnownMode.Value / 100) % 10) & 5) != 5)
                        {
                            int o = (dirKnownMode.Value / 100) % 10;
                            int g = (dirKnownMode.Value / 10) % 10;
                            int ot = dirKnownMode.Value % 10;
                            verifiedOriginalPerms = new RemotePermissions(o, g, ot, dirKnownSpecial ?? 0);
                        }
                    }

                    if (verifiedOriginalPerms.HasValue)
                    {
                        var origP = verifiedOriginalPerms.Value;
                        var tempP = new RemotePermissions(origP.Owner | 5, origP.Group, origP.Others, origP.Special);
                        bool tempUnlocked = false;
                        try
                        {
                            await setPermissionsWithKindAsync(dir, true, tempP.DecimalOctalMode, origP.Special, ct);
                            tempUnlocked = true;
                            activeTempUnlocks.Add((dir, origP, tempP, FromUncertainDispatch: false));
                            log?.Invoke($"[CHMOD Temp Unlock] 読取権限不足の親フォルダを一時解除しました ({origP.FormatDisplay()} -> {tempP.FormatDisplay()}): {dir}");
                        }
                        catch (RemoteChmodCanceledBeforeDispatchException)
                        {
                            AddRemainingWork(appliedPaths.Contains(dir) ? 0 : 1, (applyToDirectories || applyToFiles) ? 1 : 0);
                            throw;
                        }
                        catch (OperationCanceledException oce) when (ct.IsCancellationRequested)
                        {
                            // P2-01 (v1.2.2): 一時解除コマンド送信後の応答待ち中断ではサーバーが tempP を既に適用済みの可能性があるため、
                            // 必ず activeTempUnlocks に登録して最終後始末で実状態を確認・復元（または結果未確認へ計上）する。
                            activeTempUnlocks.Add((dir, origP, tempP, FromUncertainDispatch: true));
                            AddRemainingWork(appliedPaths.Contains(dir) ? 0 : 1, (applyToDirectories || applyToFiles) ? 1 : 0);
                            log?.Invoke($"[CHMOD Temp Unlock Uncertain] 一時解除 ({tempP.FormatDisplay()}) の応答待ち中に中断されたため実状態を確認・復元します: {dir}");
                            throw new RemoteChmodDispatchUncertainException(dir, oce);
                        }
                        catch (Exception unlockEx)
                        {
                            // P2-03 (v1.2.3): プロトコル拒否 (550 等) 以外の通信切断・タイムアウト等では、
                            // サーバーが一時解除 (tempP) を既に適用した後に切断された可能性があるため、
                            // 復元・実状態確認を試み、確認不能なら結果未確認 (UncertainCount / UncertainPaths) へ確実に計上する。
                            // P2-03 (v1.2.5): 1 回目が 421/切断等で結果不確定だった場合は 2 回目の 550 を確定拒否とみなさず実状態を確認・復元する
                            bool isDefiniteRejection =
                                unlockEx is not RemoteChmodPriorAttemptUncertainException &&
                                (IsFtpProtocolRejection(unlockEx) ||
                                 unlockEx is NotSupportedException or InvalidOperationException or RemoteSymlinkSkippedException);
                            if (!isDefiniteRejection)
                            {
                                activeTempUnlocks.Add((dir, origP, tempP, FromUncertainDispatch: true));
                                string restoreNote = await RestoreSingleTempUnlockIfActiveAsync(dir);
                                failed++;
                                errors.Add($"{dir} (一時権限解除後の通信異常・状態要確認){restoreNote}: {unlockEx.Message}");
                                log?.Invoke($"[CHMOD Temp Unlock Disconnect] {dir}{restoreNote}: {unlockEx.Message}");
                                continue;
                            }

                            failed++;
                            errors.Add($"{dir} (配下列挙失敗・権限解除不可): {unlockEx.Message}");
                            log?.Invoke($"[CHMOD Scan Error] {dir}: {unlockEx.Message}");
                            continue;
                        }

                        if (tempUnlocked)
                        {
                            try
                            {
                                children = await listDirectoryAsync(dir, ct);
                            }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested)
                            {
                                // 外側の最終後始末 (RestoreAllRemainingTempUnlocksChildToParentAsync) で確実に元へ戻す
                                AddRemainingWork(1, (applyToDirectories || applyToFiles) ? 1 : 0);
                                throw;
                            }
                            catch (Exception retryEx)
                            {
                                string restoreNote = await RestoreSingleTempUnlockIfActiveAsync(dir);
                                failed++;
                                errors.Add($"{dir} (配下列挙失敗){restoreNote}: {retryEx.Message}");
                                log?.Invoke($"[CHMOD Scan Error] {dir}{restoreNote}: {retryEx.Message}");
                                continue;
                            }
                        }
                        else
                        {
                            continue;
                        }
                    }
                    else
                    {
                        failed++;
                        string detail = string.IsNullOrEmpty(unlockSkipReason)
                            ? $"{dir} (配下列挙失敗): {listEx.Message}"
                            : $"{dir} (保留: {unlockSkipReason}): {listEx.Message}";
                        errors.Add(detail);
                        log?.Invoke($"[CHMOD Scan Error] {detail}");
                        continue;
                    }
                }

                // 親ディレクトリ自身はフォルダ適用対象の場合のみ、配下処理が終わった「後」に変更するよう積む
                if (applyToDirectories)
                {
                    stack.Push((dir, dirKnownSpecial, dirKnownMode, true));
                }

                var childDirs = new List<(string Path, int? KnownSpecial, int? KnownBasicMode)>();
                var childFiles = new List<(string Path, int? KnownSpecial)>();
                var seenChildPaths = new HashSet<string>(StringComparer.Ordinal);
                foreach (var child in children)
                {
                    if (child == null || child.Name is "." or "..") continue;

                    string childPath = string.IsNullOrWhiteSpace(child.FullName)
                        ? (dir == "/" ? "/" + child.Name : dir.TrimEnd('/') + "/" + child.Name)
                        : child.FullName;

                    try
                    {
                        childPath = ValidateExactRemotePath(childPath);
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        errors.Add($"{childPath}: {ex.Message}");
                        continue;
                    }

                    if (!seenChildPaths.Add(childPath)) continue;

                    // 再帰 CHMOD ではシンボリックリンクを絶対に辿らず、リンク先への誤適用を防ぐ
                    if (child.Type == FtpObjectType.Link)
                    {
                        skippedSymlinks++;
                        log?.Invoke($"[CHMOD Skip Symlink] {childPath}");
                        continue;
                    }

                    bool hasChildPerms = RemotePermissionHelper.TryExtractFromFtpListItem(child, out var childPerms);
                    int? childSpecial = hasChildPerms ? childPerms.Special : null;
                    int? childBasicMode = hasChildPerms ? (childPerms.Owner * 100 + childPerms.Group * 10 + childPerms.Others) : null;
                    bool childIsDir = child.Type == FtpObjectType.Directory;
                    if (childIsDir)
                    {
                        if (visitedDirs.Add(childPath))
                        {
                            childDirs.Add((childPath, childSpecial, childBasicMode));
                        }
                    }
                    else
                    {
                        childFiles.Add((childPath, childSpecial));
                    }
                }

                if (ct.IsCancellationRequested)
                {
                    int remFiles = applyToFiles ? childFiles.Count : 0;
                    int remDirApply = applyToDirectories ? childDirs.Count : 0;
                    int remDirScan = (applyToDirectories || applyToFiles) ? childDirs.Count : 0;
                    AddRemainingWork(remFiles + remDirApply, remDirScan);
                    throw new RemoteChmodCanceledBeforeDispatchException(dir);
                }

                if (applyToFiles)
                {
                    for (int i = 0; i < childFiles.Count; i++)
                    {
                        try
                        {
                            await ApplySingleAsync(childFiles[i].Path, isDir: false, childFiles[i].KnownSpecial, verifySymlinkBeforeApply: false);
                        }
                        catch (RemoteChmodDispatchUncertainException)
                        {
                            int remDirApply = applyToDirectories ? childDirs.Count : 0;
                            int remDirScan = (applyToDirectories || applyToFiles) ? childDirs.Count : 0;
                            AddRemainingWork((childFiles.Count - i - 1) + remDirApply, remDirScan);
                            throw;
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            int remDirApply = applyToDirectories ? childDirs.Count : 0;
                            int remDirScan = (applyToDirectories || applyToFiles) ? childDirs.Count : 0;
                            AddRemainingWork((childFiles.Count - i) + remDirApply, remDirScan);
                            throw;
                        }
                    }
                }

                for (int i = childDirs.Count - 1; i >= 0; i--)
                {
                    stack.Push((childDirs[i].Path, childDirs[i].KnownSpecial, childDirs[i].KnownBasicMode, false));
                }
            }
        }

        for (int targetIdx = 0; targetIdx < targets.Count; targetIdx++)
        {
            if (ct.IsCancellationRequested)
            {
                isCanceled = true;
                var (remConf, remUnsc) = CountRemainingTopTargets(targetIdx);
                unprocessedCount += remConf;
                unscannedDirectoryCount += remUnsc;
                log?.Invoke($"[CHMOD Canceled] ユーザー操作により中断しました (適用済み: {succeeded}, 結果未確認: {uncertainCount}, 確認済み未処理: {unprocessedCount}, 未走査フォルダ: {unscannedDirectoryCount})");
                break;
            }

            var t = targets[targetIdx];
            bool enteredRecursiveWalk = false;
            try
            {
                string exact;
                try
                {
                    exact = ValidateExactRemotePath(t.FullName);
                }
                catch (Exception ex)
                {
                    failed++;
                    errors.Add($"{t.FullName}: {ex.Message}");
                    continue;
                }

                if (exact == "/")
                {
                    failed++;
                    errors.Add("/: ルートディレクトリ (/) のパーミッション変更は安全のためブロックしました。");
                    continue;
                }

                // P2-04 (v1.1.29): 直接選択またはチェック混在で渡されたシンボリックリンクも対象外としてスキップ
                if (t.IsSymlink)
                {
                    skippedSymlinks++;
                    log?.Invoke($"[CHMOD Skip Symlink] {exact}");
                    continue;
                }

                // 直接選択項目は適用・走査前にサーバー側でもシンボリックリンクでないことを再確認
                if (checkIsSymlinkAsync != null)
                {
                    try
                    {
                        if (await checkIsSymlinkAsync(exact, ct))
                        {
                            skippedSymlinks++;
                            log?.Invoke($"[CHMOD Skip Symlink] {exact}");
                            continue;
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        errors.Add($"{exact} (種別確認失敗): {ex.Message}");
                        log?.Invoke($"[CHMOD Link Check Error] {exact}: {ex.Message}");
                        continue;
                    }
                }

                if (!recursive)
                {
                    await ApplySingleAsync(exact, t.IsDirectory, t.KnownSpecialBits, verifySymlinkBeforeApply: false, bypassScopeFilter: true);
                }
                else if (t.IsDirectory)
                {
                    enteredRecursiveWalk = true;
                    await ProcessDirectoryPostOrderAsync(exact, t.KnownSpecialBits, t.KnownBasicMode);
                }
                else
                {
                    await ApplySingleAsync(exact, isDir: false, t.KnownSpecialBits, verifySymlinkBeforeApply: false);
                }
            }
            catch (RemoteChmodDispatchUncertainException)
            {
                isCanceled = true;
                var (remConf, remUnsc) = CountRemainingTopTargets(targetIdx + 1);
                unprocessedCount += remConf;
                unscannedDirectoryCount += remUnsc;
                log?.Invoke($"[CHMOD Canceled] ユーザー操作により中断しました (適用済み: {succeeded}, 結果未確認: {uncertainCount}, 確認済み未処理: {unprocessedCount}, 未走査フォルダ: {unscannedDirectoryCount})");
                break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                isCanceled = true;
                var (remConf, remUnsc) = enteredRecursiveWalk
                    ? CountRemainingTopTargets(targetIdx + 1)
                    : CountRemainingTopTargets(targetIdx);
                unprocessedCount += remConf;
                unscannedDirectoryCount += remUnsc;
                log?.Invoke($"[CHMOD Canceled] ユーザー操作により中断しました (適用済み: {succeeded}, 結果未確認: {uncertainCount}, 確認済み未処理: {unprocessedCount}, 未走査フォルダ: {unscannedDirectoryCount})");
                break;
            }
        }

        // P2-01 (v1.2.1): 中断等で最終適用に到達しなかった一時解除フォルダを子→親の順で確実に復元する
        await RestoreAllRemainingTempUnlocksChildToParentAsync();

        return new RemoteChmodResult(succeeded, failed, skippedSymlinks, errors, isCanceled, unprocessedCount, uncertainCount, uncertainPaths, unscannedDirectoryCount, warnings);
    }

    /// <summary>
    /// P2-10 / P2-11: 明示的なスタック走査により、アクセス拒否フォルダ・読取不能ファイル・シンボリックリンクを
    /// 1件もサイレント無視せず正確に列挙・集計する。
    /// </summary>
    private static bool AreSameLocalSourcePath(string a, string b)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(a, b, cmp);
    }

    private static bool TryRegisterUploadDestinationOrRecordConflict(
        Dictionary<string, string> seenRemoteToLocal,
        string remoteDest,
        string localPath,
        long fileSize,
        string localBaseDir,
        string siteKey,
        FtpConnectionInfo? connInfo,
        string sessionId,
        List<FailedTransferItem> errors,
        Action<string>? log)
    {
        if (seenRemoteToLocal.TryGetValue(remoteDest, out string? existingLocal))
        {
            if (AreSameLocalSourcePath(existingLocal, localPath))
            {
                return false;
            }

            string msg = $"同じアップロード先 ({remoteDest}) へ別フォルダの同名ファイルが競合したため送信しませんでした（採用済み: {existingLocal} / 未送信: {localPath}）";
            log?.Invoke($"[同一宛先衝突] {msg}");
            // P2-01 (v1.2.3): 同名競合で除外した項目は TransferJobKind.UploadConflict として記録し、
            // 「失敗ファイルを一括再試行」で採用済みファイルを誤上書きしないよう自動再送対象から分離する。
            errors.Add(new FailedTransferItem(
                new TransferJob(remoteDest, localPath, Math.Max(0, fileSize), true, TransferJobKind.UploadConflict, localBaseDir),
                msg,
                DateTime.Now,
                siteKey,
                connInfo?.Host ?? "",
                connInfo?.Port ?? 0,
                connInfo?.User ?? "",
                sessionId));
            return false;
        }
        seenRemoteToLocal[remoteDest] = localPath;
        return true;
    }

    /// <summary>
    /// P1-02 (v1.2.3): 最上位で選択・ドロップされた複数フォルダ（またはフォルダとファイル）が
    /// 同一のリモート先パス（例: /site/assets）へ競合する場合、確認画面の予告どおり先頭項目のみを採用し、
    /// 2 番目以降のフォルダ配下は一切列挙・送信せず TransferJobKind.UploadConflict として記録する。
    /// </summary>
    /// <summary>
    /// P1-02 / P1-03 (v1.2.4): 確認画面の採用順 (FormatUploadConfirmDisplayItems) と完全に一致する順序で、
    /// ローカル存在確認やフォルダ探索を始める「前」に最上位の同一宛先競合を事前確定する。
    /// ・先頭項目のみを AdoptedTargets へ残し、2 番目以降の同名ファイル／フォルダは即座に TransferJobKind.UploadConflict へ分離する。
    /// ・これにより、確認画面表示中に先頭／除外側が移動されても除外側が代替送信・再試行されることを構造的に防止し、
    ///   探索中のどのタイミングでキャンセルしても再試行リストへ除外側が混入しない。
    /// </summary>
    internal static (List<LocalSelectionTarget> AdoptedTargets, List<FailedTransferItem> ConflictErrors) PartitionApprovedUploadTopTargets(
        IReadOnlyList<LocalSelectionTarget> rawTargets,
        string remoteBaseDir,
        string siteKey,
        FtpConnectionInfo? connInfo,
        string sessionId,
        Action<string>? log = null)
    {
        var adopted = new List<LocalSelectionTarget>();
        var conflictErrors = new List<FailedTransferItem>();
        var seenTopDest = new Dictionary<string, string>(StringComparer.Ordinal);
        string cleanRemoteBase = ValidateExactRemotePath(remoteBaseDir).TrimEnd('/');

        foreach (var t in rawTargets)
        {
            if (string.IsNullOrWhiteSpace(t.LocalPath)) continue;
            string noTrailSep = t.LocalPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string leaf = Path.GetFileName(noTrailSep);
            if (string.IsNullOrEmpty(leaf))
            {
                adopted.Add(t);
                continue;
            }
            string remDest = $"{cleanRemoteBase}/{leaf}";
            if (seenTopDest.TryGetValue(remDest, out string? existingLocal))
            {
                if (AreSameLocalSourcePath(existingLocal, t.LocalPath))
                {
                    continue;
                }
                string kindLabel = t.IsDirectory ? "同名フォルダ" : "同名ファイル";
                string msg = $"同じアップロード先 ({remDest}) へ別場所の{kindLabel}が競合したため、先頭項目のみを採用し送信しませんでした（採用済み: {existingLocal} / 未送信: {t.LocalPath}）";
                log?.Invoke($"[同一宛先衝突] {msg}");
                long sz = 0;
                if (!t.IsDirectory)
                {
                    try { if (File.Exists(t.LocalPath)) sz = new FileInfo(t.LocalPath).Length; } catch { }
                }
                conflictErrors.Add(new FailedTransferItem(
                    new TransferJob(remDest, t.LocalPath, Math.Max(0, sz), true, TransferJobKind.UploadConflict, t.IsDirectory ? t.LocalPath : (Path.GetDirectoryName(t.LocalPath) ?? "")),
                    msg,
                    DateTime.Now,
                    siteKey,
                    connInfo?.Host ?? "",
                    connInfo?.Port ?? 0,
                    connInfo?.User ?? "",
                    sessionId));
                continue;
            }

            seenTopDest[remDest] = t.LocalPath;
            adopted.Add(t);
        }

        return (adopted, conflictErrors);
    }

    private static bool TryRegisterTopLevelUploadDestinationOrRecordConflict(
        Dictionary<string, string> seenTopLevelRemoteToLocal,
        string remoteDest,
        string localPath,
        bool isDirectory,
        long fileSize,
        string localBaseDir,
        string siteKey,
        FtpConnectionInfo? connInfo,
        string sessionId,
        List<FailedTransferItem> errors,
        Action<string>? log)
    {
        if (seenTopLevelRemoteToLocal.TryGetValue(remoteDest, out string? existingLocal))
        {
            if (AreSameLocalSourcePath(existingLocal, localPath))
            {
                return false;
            }

            string kindLabel = isDirectory ? "同名フォルダ" : "同名ファイル";
            string msg = $"同じアップロード先 ({remoteDest}) へ別場所の{kindLabel}が競合したため、先頭項目のみを採用し送信しませんでした（採用済み: {existingLocal} / 未送信: {localPath}）";
            log?.Invoke($"[同一宛先衝突] {msg}");
            errors.Add(new FailedTransferItem(
                new TransferJob(remoteDest, localPath, Math.Max(0, fileSize), true, TransferJobKind.UploadConflict, localBaseDir),
                msg,
                DateTime.Now,
                siteKey,
                connInfo?.Host ?? "",
                connInfo?.Port ?? 0,
                connInfo?.User ?? "",
                sessionId));
            return false;
        }
        seenTopLevelRemoteToLocal[remoteDest] = localPath;
        return true;
    }

    private static void EnumerateLocalDirectoryExplicit(
        string rootDir,
        string remoteDirPrefix,
        string siteKey,
        FtpConnectionInfo? connInfo,
        string sessionId,
        Dictionary<string, string> seenRemoteToLocal,
        List<TransferJob> jobs,
        List<FailedTransferItem> scanErrors,
        Action<string>? log,
        Action<int, string>? onScanProgress,
        CancellationToken ct,
        ref int dirFileCount,
        ref long dirBytes)
    {
        var stack = new Stack<string>();
        stack.Push(rootDir);

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            string curDir = stack.Pop();

            try
            {
                ValidateNoReparsePointFromRoot(curDir);
            }
            catch (Exception ex)
            {
                string relDir = Path.GetRelativePath(rootDir, curDir).Replace('\\', '/');
                string remDir = relDir == "." ? remoteDirPrefix : $"{remoteDirPrefix}/{relDir}";
                log?.Invoke($"[セキュリティ除外] {ex.Message}");
                scanErrors.Add(new FailedTransferItem(
                    new TransferJob(remDir, curDir, 0, true, TransferJobKind.DirectoryScan, rootDir),
                    ex.Message, DateTime.Now, siteKey, connInfo?.Host ?? "", connInfo?.Port ?? 0, connInfo?.User ?? "", sessionId));
                continue;
            }

            string[] subDirs;
            string[] files;
            try
            {
                subDirs = Directory.GetDirectories(curDir);
                files = Directory.GetFiles(curDir);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                string relDir = Path.GetRelativePath(rootDir, curDir).Replace('\\', '/');
                string remDir = relDir == "." ? remoteDirPrefix : $"{remoteDirPrefix}/{relDir}";
                string msg = $"フォルダアクセス拒否/走査失敗: {ex.Message}";
                log?.Invoke($"[探索エラー] {curDir} ({ex.Message})");
                scanErrors.Add(new FailedTransferItem(
                    new TransferJob(remDir, curDir, 0, true, TransferJobKind.DirectoryScan, rootDir),
                    msg, DateTime.Now, siteKey, connInfo?.Host ?? "", connInfo?.Port ?? 0, connInfo?.User ?? "", sessionId));
                continue;
            }

            foreach (string sub in subDirs)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (IsReparsePointStrict(sub))
                    {
                        string relSub = Path.GetRelativePath(rootDir, sub).Replace('\\', '/');
                        string remSub = $"{remoteDirPrefix}/{relSub}";
                        string msg = "シンボリックリンク／ジャンクションフォルダを除外しました";
                        log?.Invoke($"[セキュリティ除外] {msg}: {sub}");
                        scanErrors.Add(new FailedTransferItem(
                            new TransferJob(remSub, sub, 0, true, TransferJobKind.DirectoryScan, rootDir),
                            msg, DateTime.Now, siteKey, connInfo?.Host ?? "", connInfo?.Port ?? 0, connInfo?.User ?? "", sessionId));
                        continue;
                    }
                    stack.Push(sub);
                }
                catch (Exception ex)
                {
                    string relSub = Path.GetRelativePath(rootDir, sub).Replace('\\', '/');
                    string remSub = $"{remoteDirPrefix}/{relSub}";
                    log?.Invoke($"[探索エラー] {sub} ({ex.Message})");
                    scanErrors.Add(new FailedTransferItem(
                        new TransferJob(remSub, sub, 0, true, TransferJobKind.DirectoryScan, rootDir),
                        ex.Message, DateTime.Now, siteKey, connInfo?.Host ?? "", connInfo?.Port ?? 0, connInfo?.User ?? "", sessionId));
                }
            }

            foreach (string file in files)
            {
                ct.ThrowIfCancellationRequested();
                string rel = Path.GetRelativePath(rootDir, file).Replace('\\', '/');
                string remoteDest = $"{remoteDirPrefix}/{rel}";
                try
                {
                    if (IsReparsePointStrict(file))
                    {
                        string msg = "シンボリックリンク／ジャンクションファイルを除外しました";
                        log?.Invoke($"[セキュリティ除外] {msg}: {file}");
                        scanErrors.Add(new FailedTransferItem(
                            new TransferJob(remoteDest, file, 0, true, TransferJobKind.FileTransfer, rootDir),
                            msg, DateTime.Now, siteKey, connInfo?.Host ?? "", connInfo?.Port ?? 0, connInfo?.User ?? "", sessionId));
                        continue;
                    }
                    var fi = new FileInfo(file);
                    long len = fi.Length;
                    if (TryRegisterUploadDestinationOrRecordConflict(
                            seenRemoteToLocal, remoteDest, file, len, rootDir, siteKey, connInfo, sessionId, scanErrors, log))
                    {
                        jobs.Add(new TransferJob(remoteDest, file, len, true, TransferJobKind.FileTransfer, rootDir));
                        dirFileCount++;
                        dirBytes += Math.Max(0, len);
                        if (jobs.Count % 50 == 0)
                        {
                            onScanProgress?.Invoke(jobs.Count, curDir);
                        }
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    log?.Invoke($"[探索エラー] 読み取り不可のためスキップ: {file} ({ex.Message})");
                    scanErrors.Add(new FailedTransferItem(
                        new TransferJob(remoteDest, file, 0, true, TransferJobKind.FileTransfer, rootDir),
                        $"読み取り不可: {ex.Message}", DateTime.Now, siteKey, connInfo?.Host ?? "", connInfo?.Port ?? 0, connInfo?.User ?? "", sessionId));
                }
            }
        }
    }

    /// <summary>
    /// P1-03: パス一覧から選択時点のファイル／フォルダ種別をスナップショット化する。
    /// 既に消失していて種類が取得できない場合のみ IsTypeUnknown=true とする。
    /// </summary>
    /// <summary>
    /// v1.2.0: エクスプローラーや左ペインからドラッグ＆ドロップされたローカルパス群を正規化・重複除去し、
    /// アップロード用の LocalSelectionTarget 配列を生成する共通ヘルパー。
    /// </summary>
    /// <summary>
    /// v1.2.0 / P1-02 (v1.2.2): エクスプローラーや左ペインからドラッグ＆ドロップされたローカルパス群を
    /// 先頭・末尾の空白（半角スペース／全角スペース \u3000 等）を一切削らずにそのまま保持して取り込む。
    /// 重複排除はボリュームの大文字・小文字区別を考慮する DeduplicateLocalSelectionTargets へ委譲する。
    /// </summary>
    public static LocalSelectionTarget[] CaptureDroppedLocalPaths(IEnumerable<string>? rawPaths)
    {
        if (rawPaths == null) return Array.Empty<LocalSelectionTarget>();
        var validPaths = new List<string>();
        foreach (string? raw in rawPaths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            validPaths.Add(raw);
        }
        return validPaths.Count == 0 ? Array.Empty<LocalSelectionTarget>() : CaptureLocalSelectionTargets(validPaths);
    }

    /// <summary>
    /// P2-02 (v1.2.2 / v1.2.3): アップロード確認ダイアログ用の表示名リストを生成する。
    /// ・非競合時は従来どおり葉名のみを表示。
    /// ・同一の葉名へ競合するグループ（例: one/data/info.txt と two/data/info.txt）では、
    ///   違いが判別できる上位フォルダ階層まで遡った最小識別パスを生成し、
    ///   9 件目以降に競合がある場合でも採用側／未送信側を承認前に確認できるよう conflictDetailLines を返す。
    /// </summary>
    public static string[] FormatUploadConfirmDisplayItems(
        IReadOnlyList<LocalSelectionTarget> targets,
        string unknownTypeTag,
        out int sameDestinationConflictCount)
        => FormatUploadConfirmDisplayItems(targets, unknownTypeTag, out sameDestinationConflictCount, out _);

    public static string[] FormatUploadConfirmDisplayItems(
        IReadOnlyList<LocalSelectionTarget> targets,
        string unknownTypeTag,
        out int sameDestinationConflictCount,
        out string[] conflictDetailLines)
    {
        sameDestinationConflictCount = 0;
        conflictDetailLines = Array.Empty<string>();
        if (targets == null || targets.Count == 0) return Array.Empty<string>();

        static string[] SplitPathSegments(string p)
        {
            string noTrailSep = p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.IsNullOrEmpty(noTrailSep)) return new[] { p };
            var segs = noTrailSep.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
            return segs.Length > 0 ? segs : new[] { noTrailSep };
        }

        static string FormatLastNSegments(string[] segs, int depth, string fullFallback)
        {
            if (depth >= segs.Length) return fullFallback;
            return string.Join("/", segs[(segs.Length - depth)..]);
        }

        var segsByIdx = new string[targets.Count][];
        var leafGroups = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (int i = 0; i < targets.Count; i++)
        {
            var segs = SplitPathSegments(targets[i].LocalPath);
            segsByIdx[i] = segs;
            string leaf = segs[^1];
            if (!leafGroups.TryGetValue(leaf, out var grp))
            {
                grp = new List<int>();
                leafGroups[leaf] = grp;
            }
            grp.Add(i);
        }

        var displayNames = new string[targets.Count];
        var detailList = new List<string>();
        string adoptedTag = LocalizationManager.T("msg.upload_conflict_adopted_tag");
        string skippedTag = LocalizationManager.T("msg.upload_conflict_skipped_tag");

        foreach (var kv in leafGroups)
        {
            var indices = kv.Value;
            if (indices.Count == 1)
            {
                int idx = indices[0];
                string leaf = segsByIdx[idx][^1];
                displayNames[idx] = targets[idx].IsTypeUnknown ? $"{leaf} {unknownTypeTag}" : leaf;
                continue;
            }

            int maxSegs = indices.Max(i => segsByIdx[i].Length);
            int chosenDepth = maxSegs;
            for (int depth = 2; depth <= maxSegs; depth++)
            {
                var uniqueLabels = new HashSet<string>(StringComparer.Ordinal);
                bool allDistinct = true;
                foreach (int idx in indices)
                {
                    string lbl = FormatLastNSegments(segsByIdx[idx], depth, targets[idx].LocalPath);
                    if (!uniqueLabels.Add(lbl))
                    {
                        allDistinct = false;
                        break;
                    }
                }
                if (allDistinct)
                {
                    chosenDepth = depth;
                    break;
                }
            }

            for (int order = 0; order < indices.Count; order++)
            {
                int idx = indices[order];
                string distinctPath = FormatLastNSegments(segsByIdx[idx], chosenDepth, targets[idx].LocalPath);
                string baseLabel = targets[idx].IsTypeUnknown ? $"{distinctPath} {unknownTypeTag}" : distinctPath;
                displayNames[idx] = baseLabel;
                if (order == 0)
                {
                    detailList.Add($"  {adoptedTag} {baseLabel}");
                }
                else
                {
                    sameDestinationConflictCount++;
                    detailList.Add($"  {skippedTag} {baseLabel}");
                }
            }
        }

        conflictDetailLines = detailList.ToArray();
        return displayNames;
    }

    public static LocalSelectionTarget[] CaptureLocalSelectionTargets(IEnumerable<string> localPaths)
    {
        var list = new List<LocalSelectionTarget>();
        foreach (string raw in localPaths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (Directory.Exists(raw)) list.Add(new LocalSelectionTarget(raw, IsDirectory: true));
            else if (File.Exists(raw)) list.Add(new LocalSelectionTarget(raw, IsDirectory: false));
            else list.Add(new LocalSelectionTarget(raw, IsDirectory: false, IsTypeUnknown: true));
        }
        return DeduplicateLocalSelectionTargets(list).ToArray();
    }

    /// <summary>
    /// P2-04 (v1.1.3): 同一アップロードバッチ内で大文字・小文字のみ異なるリモートパス（例: /dir/App.js と /dir/app.js）を検出する。
    /// Amazon S3 は仕様上キーが厳密に大文字・小文字区別のため衝突対象外とし、
    /// WebDAV / FTP / FTPS / SFTP 等（サーバー側ファイルシステムが非区別の可能性あり）で衝突グループを返す。
    /// </summary>
    internal static List<List<TransferJob>> FindUploadRemoteCaseCollisionGroups(
        IEnumerable<TransferJob> jobs,
        EncryptionOption? protocol)
    {
        if (protocol == EncryptionOption.AmazonS3)
        {
            return new List<List<TransferJob>>();
        }

        return jobs
            .Where(j => j.IsUpload && j.Kind == TransferJobKind.FileTransfer && !string.IsNullOrWhiteSpace(j.RemotePath))
            .GroupBy(j => ValidateExactRemotePath(j.RemotePath), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Select(x => ValidateExactRemotePath(x.RemotePath)).Distinct(StringComparer.Ordinal).Count() > 1)
            .Select(g => g.ToList())
            .ToList();
    }

    internal static int SeparateCaseOnlyUploadCollisions(
        List<TransferJob> jobs,
        List<FailedTransferItem> errors,
        EncryptionOption? protocol,
        string siteKey,
        FtpConnectionInfo? connInfo,
        string sessionId,
        Action<string>? log = null)
    {
        var groups = FindUploadRemoteCaseCollisionGroups(jobs, protocol);
        if (groups.Count == 0) return 0;

        var blockedPaths = new HashSet<string>(StringComparer.Ordinal);
        int blockedCount = 0;
        foreach (var grp in groups)
        {
            string collidingNames = string.Join(" / ", grp.Select(x => ValidateExactRemotePath(x.RemotePath)).Distinct(StringComparer.Ordinal));
            foreach (var job in grp)
            {
                string norm = ValidateExactRemotePath(job.RemotePath);
                blockedPaths.Add(norm);
                string msg = $"大文字・小文字のみが異なる複数ファイルが同一アップロード先へ衝突するため、意図しない上書きを防ぐ目的で送信をブロックしました ({collidingNames})";
                log?.Invoke($"[大小文字衝突ブロック] {norm} ({collidingNames})");
                errors.Add(new FailedTransferItem(
                    job,
                    msg,
                    DateTime.Now,
                    siteKey,
                    connInfo?.Host ?? "",
                    connInfo?.Port ?? 0,
                    connInfo?.User ?? "",
                    sessionId));
                blockedCount++;
            }
        }

        jobs.RemoveAll(j => j.IsUpload && j.Kind == TransferJobKind.FileTransfer && blockedPaths.Contains(ValidateExactRemotePath(j.RemotePath)));
        return blockedCount;
    }

    public static Task<TransferPreviewResult> BuildUploadPreviewAsync(
        IEnumerable<string> localPaths,
        string remoteBaseDir,
        Action<int, string>? onScanProgress,
        CancellationToken ct,
        FtpConnectionInfo? activeConn = null,
        string activeSessionId = "")
        => BuildUploadPreviewAsync(CaptureLocalSelectionTargets(localPaths), remoteBaseDir, onScanProgress, ct, activeConn, activeSessionId);

    /// <summary>
    /// アップロード対象のプレビューを最上位階層ベースで構築する（実際の転送は行わない）。
    /// P1-03: ユーザー選択時のファイル／フォルダ種別を厳格に維持し、探索前に種類が変わっていた場合は停止する。
    /// </summary>
    /// <summary>
    /// P2-02 (v1.1.2): 大文字・小文字を区別するファイルシステム（Linux ext4 等）では App.js と app.js を
    /// 別々の送信対象として保持し、非区別ボリューム（Windows / 標準 macOS APFS）のみ大小文字無視で重複排除する。
    /// </summary>
    internal static List<LocalSelectionTarget> DeduplicateLocalSelectionTargets(IEnumerable<LocalSelectionTarget> localTargets)
    {
        var result = new List<LocalSelectionTarget>();
        var seenCaseSensitive = new HashSet<string>(StringComparer.Ordinal);
        var seenCaseInsensitive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var t in localTargets)
        {
            if (string.IsNullOrWhiteSpace(t.LocalPath)) continue;
            string? parentDir = Path.GetDirectoryName(t.LocalPath);
            bool isCaseSensitive = !OperatingSystem.IsWindows() &&
                !string.IsNullOrWhiteSpace(parentDir) &&
                PlatformServices.PathService.IsDirectoryCaseSensitive(parentDir);

            if (isCaseSensitive)
            {
                if (seenCaseSensitive.Add(t.LocalPath)) result.Add(t);
            }
            else
            {
                if (seenCaseInsensitive.Add(t.LocalPath)) result.Add(t);
            }
        }
        return result;
    }

    public static Task<TransferPreviewResult> BuildUploadPreviewAsync(
        IEnumerable<LocalSelectionTarget> localTargets,
        string remoteBaseDir,
        Action<int, string>? onScanProgress,
        CancellationToken ct,
        FtpConnectionInfo? activeConn = null,
        string activeSessionId = "")
    {
        var dedupedTargets = DeduplicateLocalSelectionTargets(localTargets);
        return Task.Run(() =>
        {
            string siteKey = activeConn == null ? "" : BuildSiteKey(activeConn);
            string cleanRemoteBase = ValidateExactRemotePath(remoteBaseDir).TrimEnd('/');
            var (targetList, preConflicts) = PartitionApprovedUploadTopTargets(
                dedupedTargets, cleanRemoteBase, siteKey, activeConn, activeSessionId);
            var topEntries = new List<PreviewTopEntry>();
            var allJobs = new List<TransferJob>();
            var scanErrors = new List<FailedTransferItem>(preConflicts);
            var seenRemoteToLocal = new Dictionary<string, string>(StringComparer.Ordinal);
            var seenTopLevelRemoteToLocal = new Dictionary<string, string>(StringComparer.Ordinal);

            try
            {
                foreach (var target in targetList)
                {
                    ct.ThrowIfCancellationRequested();
                    string path = target.LocalPath;
                    string leafName = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    string remPath = string.IsNullOrWhiteSpace(leafName) ? cleanRemoteBase : $"{cleanRemoteBase}/{leafName}";
                    TransferJobKind expectedKind = target.IsTypeUnknown
                        ? TransferJobKind.MissingLocalPath
                        : (target.IsDirectory ? TransferJobKind.DirectoryScan : TransferJobKind.FileTransfer);

                    try
                    {
                        ValidateNoReparsePointFromRoot(path);
                    }
                    catch (Exception ex)
                    {
                        var errKind = target.IsTypeUnknown
                            ? (Directory.Exists(path) ? TransferJobKind.DirectoryScan : (File.Exists(path) ? TransferJobKind.FileTransfer : TransferJobKind.MissingLocalPath))
                            : expectedKind;
                        scanErrors.Add(new FailedTransferItem(
                            new TransferJob(remPath, path, 0, true, errKind, path),
                            ex.Message, DateTime.Now, siteKey, activeConn?.Host ?? "", activeConn?.Port ?? 0, activeConn?.User ?? "", activeSessionId));
                        continue;
                    }

                    bool existsAsFile = File.Exists(path);
                    bool existsAsDir = Directory.Exists(path);

                    // P1-03: 選択時の種別と実行時の実体種別が矛盾している場合は送信範囲拡大を防ぐため即座に停止
                    if (!target.IsTypeUnknown && !target.IsDirectory && existsAsDir)
                    {
                        scanErrors.Add(new FailedTransferItem(
                            new TransferJob(remPath, path, 0, true, TransferJobKind.FileTransfer, Path.GetDirectoryName(path) ?? ""),
                            $"選択時は通常ファイルでしたが探索時にフォルダへ変化しているため、意図しないフォルダ全体送信を防ぐ目的で停止しました: {path}",
                            DateTime.Now, siteKey, activeConn?.Host ?? "", activeConn?.Port ?? 0, activeConn?.User ?? "", activeSessionId));
                        continue;
                    }
                    if (!target.IsTypeUnknown && target.IsDirectory && existsAsFile)
                    {
                        scanErrors.Add(new FailedTransferItem(
                            new TransferJob(remPath, path, 0, true, TransferJobKind.DirectoryScan, path),
                            $"選択時はフォルダでしたが探索時に通常ファイルへ変化しているため安全停止しました: {path}",
                            DateTime.Now, siteKey, activeConn?.Host ?? "", activeConn?.Port ?? 0, activeConn?.User ?? "", activeSessionId));
                        continue;
                    }

                    if (existsAsFile)
                    {
                        string fileName = Path.GetFileName(path);
                        string remoteDest = $"{cleanRemoteBase}/{fileName}";
                        try
                        {
                            var fi = new FileInfo(path);
                            if (TryRegisterTopLevelUploadDestinationOrRecordConflict(
                                    seenTopLevelRemoteToLocal, remoteDest, path, isDirectory: false, fi.Length, Path.GetDirectoryName(path) ?? "", siteKey, activeConn, activeSessionId, scanErrors, null) &&
                                TryRegisterUploadDestinationOrRecordConflict(
                                    seenRemoteToLocal, remoteDest, path, fi.Length, Path.GetDirectoryName(path) ?? "", siteKey, activeConn, activeSessionId, scanErrors, null))
                            {
                                allJobs.Add(new TransferJob(remoteDest, path, fi.Length, true, TransferJobKind.FileTransfer, Path.GetDirectoryName(path) ?? ""));
                                onScanProgress?.Invoke(allJobs.Count, path);
                                topEntries.Add(new PreviewTopEntry(
                                    TopName: fi.Name,
                                    IsDirectory: false,
                                    FileCount: 1,
                                    SkipCount: 0,
                                    TotalBytes: Math.Max(0, fi.Length),
                                    SourcePath: path,
                                    DestPath: remoteDest,
                                    MatchedFilterFolders: new List<string>()));
                            }
                        }
                        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                        {
                            scanErrors.Add(new FailedTransferItem(
                                new TransferJob(remoteDest, path, 0, true, TransferJobKind.FileTransfer, Path.GetDirectoryName(path) ?? ""),
                                $"読み取り不可: {ex.Message}", DateTime.Now, siteKey, activeConn?.Host ?? "", activeConn?.Port ?? 0, activeConn?.User ?? "", activeSessionId));
                        }
                    }
                    else if (existsAsDir)
                    {
                        string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        string dirName = Path.GetFileName(trimmed);
                        string displayName = string.IsNullOrWhiteSpace(dirName) ? trimmed : dirName;
                        string remoteDirPrefix = string.IsNullOrWhiteSpace(dirName)
                            ? cleanRemoteBase
                            : $"{cleanRemoteBase}/{dirName}";

                        if (!string.IsNullOrWhiteSpace(dirName) &&
                            !TryRegisterTopLevelUploadDestinationOrRecordConflict(
                                seenTopLevelRemoteToLocal, remoteDirPrefix, path, isDirectory: true, 0, path, siteKey, activeConn, activeSessionId, scanErrors, null))
                        {
                            continue;
                        }

                        int dirFileCount = 0;
                        long dirBytes = 0;

                        onScanProgress?.Invoke(allJobs.Count, path);
                        EnumerateLocalDirectoryExplicit(
                            path, remoteDirPrefix, siteKey, activeConn, activeSessionId,
                            seenRemoteToLocal, allJobs, scanErrors, null, onScanProgress, ct,
                            ref dirFileCount, ref dirBytes);

                        topEntries.Add(new PreviewTopEntry(
                            TopName: displayName,
                            IsDirectory: true,
                            FileCount: dirFileCount,
                            SkipCount: 0,
                            TotalBytes: dirBytes,
                            SourcePath: path,
                            DestPath: string.IsNullOrEmpty(remoteDirPrefix) ? "/" : remoteDirPrefix,
                            MatchedFilterFolders: new List<string>()));
                    }
                    else
                    {
                        // P1-03: 選択時の種別が判明していた場合はそのまま FileTransfer / DirectoryScan として保持し、
                        // 本当に種類不明な場合のみ MissingLocalPath として記録する
                        scanErrors.Add(new FailedTransferItem(
                            new TransferJob(remPath, path, 0, true, expectedKind, target.IsDirectory ? path : (Path.GetDirectoryName(path) ?? "")),
                            $"送信元のローカル{(target.IsTypeUnknown ? "ファイルまたはフォルダ" : (target.IsDirectory ? "フォルダ" : "ファイル"))}が見つかりません（探索開始前に移動・削除された可能性があります）: {path}",
                            DateTime.Now, siteKey, activeConn?.Host ?? "", activeConn?.Port ?? 0, activeConn?.User ?? "", activeSessionId));
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return new TransferPreviewResult(true, ValidateExactRemotePath(remoteBaseDir), "", topEntries, allJobs, allJobs.Count, 0, allJobs.Sum(j => Math.Max(0, j.Size)), WasCanceled: true, ScanErrorCount: scanErrors.Count, ScanErrors: scanErrors);
            }

            // P2-04 (v1.1.3): 同一バッチ内で大文字・小文字のみ異なるリモートパス衝突をプレビュー段階で検出・ブロック
            SeparateCaseOnlyUploadCollisions(allJobs, scanErrors, activeConn?.Encryption, siteKey, activeConn, activeSessionId);

            long totalBytes = allJobs.Sum(j => Math.Max(0, j.Size));
            int hiddenUpCount = allJobs.Count(j => DirectoryDiffEngine.IsHiddenLocalPath(j.LocalPath) || DirectoryDiffEngine.IsHiddenRemotePath(j.RemotePath));
            return new TransferPreviewResult(
                IsUpload: true,
                DestinationRoot: ValidateExactRemotePath(remoteBaseDir),
                FilterSummary: "",
                TopEntries: topEntries,
                Jobs: allJobs,
                TotalFiles: allJobs.Count,
                SkipCount: 0,
                TotalBytes: totalBytes,
                WasCanceled: false,
                ScanErrorCount: scanErrors.Count,
                ScanErrors: scanErrors,
                HiddenFileCount: hiddenUpCount);
        }, ct);
    }

    /// <summary>
    /// ダウンロード対象のプレビューを最上位階層ベースでスキャン・集計する（実際のダウンロードは行わない）。
    /// </summary>
    public async Task<TransferPreviewResult> BuildDownloadPreviewAsync(
        IEnumerable<RemoteSelectionTarget> selectedTargets,
        string targetFolderNamesInput,
        string localBaseDir,
        bool skipSameSize,
        Action<string> log,
        Action<int, string> onScanProgress,
        CancellationToken ct)
    {
        var connSnapshot = _connInfo ?? throw new InvalidOperationException("サーバーに接続してください。");
        var profileSnapshot = _negotiatedProfile;
        var lockedEnc = _establishedEncryptionMode;
        string sessionId = _activeSessionId;

        var filterSet = ParseFilterFolderNames(targetFolderNamesInput);
        bool filterEnabled = filterSet.Count > 0;
        string filterSummary = filterEnabled ? string.Join(" / ", filterSet) : "";

        string previewResourceKey = BuildResourceKey(connSnapshot);
        var ownershipIndex = DownloadPathOwnershipMap.LoadSnapshotIndexStrict();
        var topEntries = new List<PreviewTopEntry>();
        var allJobs = new List<TransferJob>();
        var scanErrors = new List<FailedTransferItem>();
        var globalSeenRemote = new HashSet<string>(StringComparer.Ordinal);
        var usedLocalPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var previewDirMapper = new RemoteDirectoryLocalPathMapper(localBaseDir);
        var previewDirLookupCache = new DirectoryEntryLookupCache();
        int totalSkip = 0;

        log(filterEnabled
            ? $"プレビュー探索開始: 対象フォルダ名 [{filterSummary}] 配下をスキャン中..."
            : "プレビュー探索開始: 選択対象のファイルをスキャン中...");

        await using var scanHolder = new DisposableConnectionHolder<IRemoteStorageClient>();
        try
        {
            var initialClient = CreateClient(connSnapshot);
            scanHolder.Current = initialClient;
            profileSnapshot = await ConnectClientAsync(initialClient, connSnapshot, profileSnapshot, ct, lockedEnc);

            foreach (var target in selectedTargets)
            {
                ct.ThrowIfCancellationRequested();

                string resourceKey = previewResourceKey;
                string targetNorm = ValidateExactRemotePath(target.FullName);
                string targetLocalDest = BuildSafeLocalPath(localBaseDir, targetNorm, out bool targetWasTransformed);

                if (!target.IsDirectory)
                {
                    if (!filterEnabled)
                    {
                        if (globalSeenRemote.Add(targetNorm))
                        {
                            string canonicalTargetNorm = ToCanonicalRemotePath(connSnapshot, targetNorm);
                            string expectedSourceKey = DownloadPathOwnershipMap.BuildSourceKey(resourceKey, canonicalTargetNorm);
                            string mappedCand = ApplyBatchDirectoryMapperToDownloadCandidate(
                                localBaseDir, targetLocalDest, targetNorm, resourceKey, previewDirMapper, ownershipIndex, out bool dirMapped, GetCanonicalRemotePrefixBase(connSnapshot), previewDirLookupCache);
                            string diskSafe = ResolveDownloadLocalPathWithOwnershipMap(
                                localBaseDir,
                                mappedCand,
                                targetNorm,
                                expectedSourceKey,
                                targetWasTransformed || dirMapped,
                                ownershipIndex,
                                dirLookupCache: previewDirLookupCache);
                            string uniqueLocal = EnsureUniqueLocalPath(diskSafe, usedLocalPaths, log, targetNorm, out bool wasBatchAliased, ownershipIndex, expectedSourceKey, previewDirMapper);
                            bool isAlias = targetWasTransformed || wasBatchAliased ||
                                !string.Equals(DownloadPathOwnershipMap.NormalizeLocalKey(uniqueLocal), DownloadPathOwnershipMap.NormalizeLocalKey(targetLocalDest), StringComparison.OrdinalIgnoreCase);
                            var job = new TransferJob(targetNorm, uniqueLocal, target.Size, false, TransferJobKind.FileTransfer, localBaseDir, targetFolderNamesInput, IsCollisionAlias: isAlias);
                            allJobs.Add(job);
                            bool willSkip = IsSameSizeLocalFile(job, skipSameSize, resourceKey, ownershipIndex, canonicalTargetNorm);
                            if (willSkip) totalSkip++;

                            // P2-07: プレビュー表示の保存先は衝突解決後の実保存先(uniqueLocal)と完全一致させる
                            topEntries.Add(new PreviewTopEntry(
                                TopName: target.Name,
                                IsDirectory: false,
                                FileCount: 1,
                                SkipCount: willSkip ? 1 : 0,
                                TotalBytes: Math.Max(0, target.Size),
                                SourcePath: targetNorm,
                                DestPath: uniqueLocal,
                                MatchedFilterFolders: new List<string>()));
                            onScanProgress(allJobs.Count, targetNorm);
                        }
                    }
                    else
                    {
                        topEntries.Add(new PreviewTopEntry(
                            TopName: target.Name,
                            IsDirectory: false,
                            FileCount: 0,
                            SkipCount: 0,
                            TotalBytes: 0,
                            SourcePath: targetNorm,
                            DestPath: targetLocalDest,
                            MatchedFilterFolders: new List<string>()));
                    }
                    continue;
                }

                var targetJobs = new List<TransferJob>();
                var visitedDirs = new HashSet<string>(StringComparer.Ordinal);
                var matchedDirs = new List<string>();
                bool startsInsideTarget = !filterEnabled || filterSet.Contains(target.Name);

                await ScanRecursiveAsync(
                    scanHolder,
                    connSnapshot,
                    profileSnapshot,
                    lockedEnc,
                    sessionId,
                    targetNorm,
                    filterEnabled,
                    filterSet,
                    targetFolderNamesInput,
                    startsInsideTarget,
                    0,
                    visitedDirs,
                    localBaseDir,
                    targetJobs,
                    scanErrors,
                    matchedDirs,
                    log,
                    (foundInTarget, curDir) => onScanProgress(allJobs.Count + foundInTarget, curDir),
                    ct,
                    ownershipIndex,
                    previewDirLookupCache);

                if (filterEnabled && startsInsideTarget && targetJobs.Count > 0)
                {
                    matchedDirs.Insert(0, target.Name);
                }

                int addedForTarget = 0;
                int skippedForTarget = 0;
                long bytesForTarget = 0;
                int redirectedCount = 0;
                string expectedDestPrefix = EnsureTrailingDirectorySeparator(NormalizeDirectoryPathPreservingRoot(targetLocalDest));
                var resolvedTopDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var j in targetJobs)
                {
                    if (!globalSeenRemote.Add(j.RemotePath)) continue;
                    string canonicalJobRemote = ToCanonicalRemotePath(connSnapshot, j.RemotePath);
                    string expectedSourceKey = DownloadPathOwnershipMap.BuildSourceKey(resourceKey, canonicalJobRemote);
                    string rawNormal = BuildSafeLocalPath(localBaseDir, j.RemotePath, out bool wasSanitized);
                    string mappedCand = ApplyBatchDirectoryMapperToDownloadCandidate(
                        localBaseDir, j.LocalPath, j.RemotePath, resourceKey, previewDirMapper, ownershipIndex, out bool dirMapped, GetCanonicalRemotePrefixBase(connSnapshot), previewDirLookupCache);
                    string diskSafe = ResolveDownloadLocalPathWithOwnershipMap(
                        localBaseDir, mappedCand, j.RemotePath, expectedSourceKey, wasSanitized || dirMapped, ownershipIndex, dirLookupCache: previewDirLookupCache);
                    string uniqueLocal = EnsureUniqueLocalPath(diskSafe, usedLocalPaths, log, j.RemotePath, out bool wasBatchAliased, ownershipIndex, expectedSourceKey, previewDirMapper);
                    bool isAlias = j.IsCollisionAlias || wasSanitized || wasBatchAliased ||
                        !string.Equals(DownloadPathOwnershipMap.NormalizeLocalKey(uniqueLocal), DownloadPathOwnershipMap.NormalizeLocalKey(rawNormal), StringComparison.OrdinalIgnoreCase);
                    var resolvedJob = (uniqueLocal == j.LocalPath && isAlias == j.IsCollisionAlias)
                        ? j
                        : j with { LocalPath = uniqueLocal, IsCollisionAlias = isAlias };
                    allJobs.Add(resolvedJob);
                    addedForTarget++;
                    bytesForTarget += Math.Max(0, resolvedJob.Size);
                    if (!resolvedJob.LocalPath.StartsWith(expectedDestPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        redirectedCount++;
                    }
                    string? parentD = Path.GetDirectoryName(resolvedJob.LocalPath);
                    if (!string.IsNullOrEmpty(parentD)) resolvedTopDirs.Add(parentD);
                    if (IsSameSizeLocalFile(resolvedJob, skipSameSize, resourceKey, ownershipIndex, canonicalJobRemote))
                    {
                        skippedForTarget++;
                        totalSkip++;
                    }
                }

                // P2-04: フォルダ配下の実保存先が衝突回避で別フォルダ/別名へ分離された場合もプレビューへ明示反映
                string dirDisplayDest = targetLocalDest;
                if (redirectedCount > 0)
                {
                    dirDisplayDest = resolvedTopDirs.Count == 1
                        ? resolvedTopDirs.First()
                        : $"{targetLocalDest} (+{redirectedCount} redirected)";
                }

                topEntries.Add(new PreviewTopEntry(
                    TopName: target.Name,
                    IsDirectory: true,
                    FileCount: addedForTarget,
                    SkipCount: skippedForTarget,
                    TotalBytes: bytesForTarget,
                    SourcePath: targetNorm,
                    DestPath: dirDisplayDest,
                    MatchedFilterFolders: matchedDirs.Distinct(StringComparer.OrdinalIgnoreCase).ToList()));
            }
        }
        catch (OperationCanceledException)
        {
            return new TransferPreviewResult(false, localBaseDir, filterSummary, topEntries, allJobs, allJobs.Count, totalSkip, allJobs.Sum(j => Math.Max(0, j.Size)), WasCanceled: true, ScanErrorCount: scanErrors.Count, ScanErrors: scanErrors, ResourceKey: previewResourceKey);
        }

        long totalBytes = allJobs.Sum(j => Math.Max(0, j.Size));
        log($"プレビュー探索完了: 対象 {allJobs.Count:N0} ファイル (スキップ予定: {totalSkip:N0} / 探索エラー: {scanErrors.Count:N0})");
        int hiddenDlCount = allJobs.Count(j => DirectoryDiffEngine.IsHiddenRemotePath(j.RemotePath));
        return new TransferPreviewResult(
            IsUpload: false,
            DestinationRoot: localBaseDir,
            FilterSummary: filterSummary,
            TopEntries: topEntries,
            Jobs: allJobs,
            TotalFiles: allJobs.Count,
            SkipCount: totalSkip,
            TotalBytes: totalBytes,
            WasCanceled: false,
            ScanErrorCount: scanErrors.Count,
            ScanErrors: scanErrors,
            ResourceKey: previewResourceKey,
            HiddenFileCount: hiddenDlCount);
    }

    /// <summary>
    /// P1-01 / P1-02 / P2-04: 同一サイズスキップの統一判定。
    /// ・所有権エントリが未確定(Confirmed=false / 配置失敗・予約中)の場合は絶対にスキップしない
    /// ・別のリモートファイルが所有している場合は絶対にスキップしない
    /// ・所有権マップの読込失敗・破損時はスキップせず実ダウンロード側で安全停止させる
    /// </summary>
    public static bool IsSameSizeLocalFile(TransferJob job, bool skipSameSize, string? resourceKey = null)
        => IsSameSizeLocalFile(job, skipSameSize, resourceKey, ownershipSnapshot: null);

    internal static bool IsJobAliasOrTransformedPath(TransferJob job, string? fallbackBaseDir = null)
    {
        if (job.IsCollisionAlias) return true;
        string baseDir = !string.IsNullOrWhiteSpace(job.LocalBaseDir) ? job.LocalBaseDir : (fallbackBaseDir ?? "");
        if (string.IsNullOrWhiteSpace(baseDir)) return false;
        try
        {
            string rawNormal = BuildSafeLocalPath(baseDir, job.RemotePath, out bool wasSanitized);
            if (wasSanitized) return true;
            return !string.Equals(
                DownloadPathOwnershipMap.NormalizeLocalKey(job.LocalPath),
                DownloadPathOwnershipMap.NormalizeLocalKey(rawNormal),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return true;
        }
    }

    internal static bool IsSameSizeLocalFile(
        TransferJob job,
        bool skipSameSize,
        string? resourceKey,
        DownloadOwnershipIndex? ownershipIndex,
        string? canonicalRemotePathOverride = null)
        => IsSameSizeLocalFile(
            job,
            skipSameSize,
            resourceKey,
            ownershipIndex?.Entries,
            ownershipIndex?.StrictUntrackedExistingProtection,
            canonicalRemotePathOverride);

    internal static bool IsSameSizeLocalFile(
        TransferJob job,
        bool skipSameSize,
        string? resourceKey,
        IReadOnlyDictionary<string, DownloadOwnershipEntry>? ownershipSnapshot,
        bool? strictUntrackedOverride = null,
        string? canonicalRemotePathOverride = null)
    {
        if (!skipSameSize || job.IsUpload || job.Size < 0) return false;
        try
        {
            if (!File.Exists(job.LocalPath)) return false;
            if (new FileInfo(job.LocalPath).Length != job.Size) return false;

            DownloadOwnershipEntry? entry;
            bool strictUntracked;
            if (ownershipSnapshot != null)
            {
                ownershipSnapshot.TryGetValue(DownloadPathOwnershipMap.NormalizeLocalKey(job.LocalPath), out entry);
                strictUntracked = strictUntrackedOverride ?? false;
            }
            else
            {
                var (liveEntry, liveStrict) = DownloadPathOwnershipMap.TryGetEntryWithPolicyStrict(job.LocalPath);
                entry = liveEntry;
                strictUntracked = strictUntrackedOverride ?? liveStrict;
            }

            if (entry != null)
            {
                if (!entry.Confirmed) return false;
                if (string.IsNullOrWhiteSpace(resourceKey)) return false;
                string effectiveRemote = string.IsNullOrWhiteSpace(canonicalRemotePathOverride)
                    ? job.RemotePath
                    : canonicalRemotePathOverride;
                string expectedOwner = DownloadPathOwnershipMap.BuildSourceKey(resourceKey, effectiveRemote);
                if (!DownloadPathOwnershipMap.IsExactTrustedOwnerMatch(entry.SourceKey, expectedOwner))
                {
                    return false;
                }
                return true;
            }

            // P1-01: ベースJSON欠落の区別不能な移行環境では、所有権不明な既存ファイルを同一サイズだけで無条件スキップしない
            if (strictUntracked || IsJobAliasOrTransformedPath(job))
            {
                return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool ShouldSkipSameSizeDownloadLiveVerified(
        TransferJob job,
        bool skipSameSize,
        string resourceKey,
        IReadOnlyDictionary<string, DownloadOwnershipEntry>? batchSnapshot,
        bool candidateExistedBeforeDownload = true,
        bool? strictUntrackedOverride = null,
        string? canonicalRemotePathOverride = null)
    {
        if (!candidateExistedBeforeDownload)
        {
            return false;
        }
        if (!IsSameSizeLocalFile(job, skipSameSize, resourceKey, batchSnapshot, strictUntrackedOverride, canonicalRemotePathOverride))
        {
            return false;
        }
        return IsSameSizeLocalFile(job, skipSameSize, resourceKey, ownershipSnapshot: null, canonicalRemotePathOverride: canonicalRemotePathOverride);
    }

    internal static async Task<bool> ShouldSkipSameSizeDownloadWithLiveRemoteSizeAsync(
        TransferJob job,
        bool skipSameSize,
        string resourceKey,
        IReadOnlyDictionary<string, DownloadOwnershipEntry>? batchSnapshot,
        bool candidateExistedBeforeDownload,
        Func<CancellationToken, Task<long>> getLiveRemoteSizeAsync,
        CancellationToken ct,
        bool? strictUntrackedOverride = null,
        string? canonicalRemotePathOverride = null)
    {
        if (!ShouldSkipSameSizeDownloadLiveVerified(job, skipSameSize, resourceKey, batchSnapshot, candidateExistedBeforeDownload, strictUntrackedOverride, canonicalRemotePathOverride))
        {
            return false;
        }

        long liveRemoteSize;
        try
        {
            liveRemoteSize = await getLiveRemoteSizeAsync(ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }

        if (liveRemoteSize < 0)
        {
            return false;
        }

        var refreshedJob = liveRemoteSize == job.Size ? job : job with { Size = liveRemoteSize };
        return ShouldSkipSameSizeDownloadLiveVerified(
            refreshedJob, skipSameSize, resourceKey, batchSnapshot: null, candidateExistedBeforeDownload, strictUntrackedOverride, canonicalRemotePathOverride);
    }

    public async Task<TransferResult> DownloadFilteredAsync(
        IEnumerable<RemoteSelectionTarget> selectedTargets,
        string targetFolderNamesCsv,
        string localBaseDir,
        int maxConcurrency,
        bool skipSameSize,
        Action<string> log,
        Action<int, string> onScanProgress,
        Action<int, int, int, int, long> onProgress,
        CancellationToken ct,
        bool enableAutoTurbo = false)
    {
        var connSnapshot = _connInfo ?? throw new InvalidOperationException("サーバーに接続してください。");
        var profileSnapshot = _negotiatedProfile;
        var lockedEnc = _establishedEncryptionMode;
        string sessionId = _activeSessionId;

        string siteKey = BuildSiteKey(connSnapshot);
        var targetList = selectedTargets.ToList();
        var filterSet = ParseFilterFolderNames(targetFolderNamesCsv);
        bool filterEnabled = filterSet.Count > 0;
        var jobs = new List<TransferJob>();
        var scanErrors = new List<FailedTransferItem>();
        var visitedDirs = new HashSet<string>(StringComparer.Ordinal);
        int processedTargetIdx = 0;
        var sessionClock = new TransferSessionClock();
        var priorPhases = new Dictionary<TransferPhaseKind, TimeSpan>();
        var scanSw = Stopwatch.StartNew();

        log(filterEnabled
            ? $"探索開始: 対象フォルダ名 [{string.Join(" / ", filterSet)}] 配下をスキャン中..."
            : "探索開始: 選択対象の全ファイルをスキャン中...");

        string resourceKey = BuildResourceKey(connSnapshot);
        var ownershipIndex = DownloadPathOwnershipMap.LoadSnapshotIndexStrict();
        var planDirLookupCache = new DirectoryEntryLookupCache();

        // P2-03: 探索用 FTP 接続のライフタイムを探索ブロックだけに限定し、ダウンロード開始前に確実に解放する
        await using (var scanHolder = new DisposableConnectionHolder<IRemoteStorageClient>())
        {
            try
            {
                var initialClient = CreateClient(connSnapshot);
                scanHolder.Current = initialClient;
                profileSnapshot = await ConnectClientAsync(initialClient, connSnapshot, profileSnapshot, ct, lockedEnc);

                for (int ti = 0; ti < targetList.Count; ti++)
                {
                    processedTargetIdx = ti;
                    var target = targetList[ti];
                    ct.ThrowIfCancellationRequested();

                    if (!target.IsDirectory)
                    {
                        if (!filterEnabled)
                        {
                            string remoteExact = ValidateExactRemotePath(target.FullName);
                            string baseLocal = BuildSafeLocalPath(localBaseDir, remoteExact, out bool transformed);
                            string localPath = ResolveDownloadLocalPathWithOwnershipMap(
                                localBaseDir, baseLocal, remoteExact,
                                DownloadPathOwnershipMap.BuildSourceKey(resourceKey, ToCanonicalRemotePath(connSnapshot, remoteExact)),
                                transformed, ownershipIndex, dirLookupCache: planDirLookupCache);
                            jobs.Add(new TransferJob(remoteExact, localPath, target.Size, false, TransferJobKind.FileTransfer, localBaseDir, targetFolderNamesCsv, InsideTargetFolder: true));
                            onScanProgress(jobs.Count, remoteExact);
                        }
                        continue;
                    }

                    bool startsInsideTarget = !filterEnabled || filterSet.Contains(target.Name);
                    await ScanRecursiveAsync(
                        scanHolder,
                        connSnapshot,
                        profileSnapshot,
                        lockedEnc,
                        sessionId,
                        ValidateExactRemotePath(target.FullName),
                        filterEnabled,
                        filterSet,
                        targetFolderNamesCsv,
                        startsInsideTarget,
                        0,
                        visitedDirs,
                        localBaseDir,
                        jobs,
                        scanErrors,
                        matchedFilterDirs: null,
                        log,
                        onScanProgress,
                        ct,
                        ownershipIndex,
                        planDirLookupCache);
                }
            }
            catch (OperationCanceledException)
            {
                var canceled = new List<FailedTransferItem>();
                foreach (var j in DeduplicateAndResolveDownloadCollisions(jobs, null, resourceKey, ownershipIndex, connSnapshot, planDirLookupCache))
                {
                    var protectedJob = (!j.IsUpload && !File.Exists(j.LocalPath) && !j.RequireNonOverwriteOnRetry)
                        ? j with { RequireNonOverwriteOnRetry = true }
                        : j;
                    canceled.Add(new FailedTransferItem(protectedJob, "探索キャンセルにより未実行", DateTime.Now, siteKey, connSnapshot.Host, connSnapshot.Port, connSnapshot.User, sessionId, IsCanceledIncomplete: true));
                }
                for (int ti = processedTargetIdx; ti < targetList.Count; ti++)
                {
                    var t = targetList[ti];
                    string remExact = ValidateExactRemotePath(t.FullName);
                    if (t.IsDirectory)
                    {
                        bool inside = !filterEnabled || filterSet.Contains(t.Name);
                        canceled.Add(new FailedTransferItem(
                            new TransferJob(remExact, localBaseDir, 0, false, TransferJobKind.DirectoryScan, localBaseDir, targetFolderNamesCsv, InsideTargetFolder: inside),
                            "リモート探索キャンセルにより未完了", DateTime.Now, siteKey, connSnapshot.Host, connSnapshot.Port, connSnapshot.User, sessionId, IsCanceledIncomplete: true));
                    }
                    else if (!filterEnabled && !jobs.Any(x => string.Equals(x.RemotePath, remExact, StringComparison.Ordinal)))
                    {
                        string baseLocal = BuildSafeLocalPath(localBaseDir, remExact, out bool transformed);
                        string resolvedLocal = ResolveDownloadLocalPathWithOwnershipMap(
                            localBaseDir, baseLocal, remExact,
                            DownloadPathOwnershipMap.BuildSourceKey(resourceKey, ToCanonicalRemotePath(connSnapshot, remExact)),
                            transformed, ownershipIndex, dirLookupCache: planDirLookupCache);
                        canceled.Add(new FailedTransferItem(
                            new TransferJob(remExact, resolvedLocal, t.Size, false, TransferJobKind.FileTransfer, localBaseDir, targetFolderNamesCsv, InsideTargetFolder: true, RequireNonOverwriteOnRetry: !File.Exists(resolvedLocal)),
                            "探索キャンセルにより未実行", DateTime.Now, siteKey, connSnapshot.Host, connSnapshot.Port, connSnapshot.User, sessionId, IsCanceledIncomplete: true));
                    }
                }
                scanSw.Stop();
                if (scanSw.Elapsed > TimeSpan.Zero) priorPhases[TransferPhaseKind.RemoteScan] = scanSw.Elapsed;
                var scanCancelReport = BuildScanCanceledPerformanceReport(connSnapshot, "Download", enableAutoTurbo, priorPhases, scanErrors.Count, canceled.Count, sessionClock: sessionClock);
                LastTransferPerformanceReport = scanCancelReport;
                return new TransferResult(
                    0, 0, scanErrors.Count, WasCanceled: true, AuthFailed: false, scanErrors,
                    CanceledCount: canceled.Count, ScanErrorCount: scanErrors.Count, CanceledItems: canceled,
                    FatalAbortReason: "リモート探索キャンセルにより未実行", PerformanceReport: scanCancelReport);
            }
        }

        scanSw.Stop();
        if (scanSw.Elapsed > TimeSpan.Zero) priorPhases[TransferPhaseKind.RemoteScan] = scanSw.Elapsed;
        var jobBuildSw = Stopwatch.StartNew();
        var uniqueJobs = DeduplicateAndResolveDownloadCollisions(jobs, log, resourceKey, ownershipIndex, connSnapshot, planDirLookupCache);
        jobBuildSw.Stop();
        if (jobBuildSw.Elapsed > TimeSpan.Zero) priorPhases[TransferPhaseKind.JobBuild] = jobBuildSw.Elapsed;
        log($"探索完了: ダウンロード対象 {uniqueJobs.Count:N0} ファイル (探索エラー: {scanErrors.Count:N0} 件)");
        var dlRes = await ExecuteJobsAsync(
            uniqueJobs, maxConcurrency, skipSameSize, overwritePolicy: null, log, onProgress, ct,
            localBaseRootDir: localBaseDir, enableAutoTurbo: enableAutoTurbo,
            priorPhaseDurations: priorPhases, priorScanErrorCount: scanErrors.Count,
            sessionClock: sessionClock);
        if (scanErrors.Count > 0)
        {
            var mergedFailures = new List<FailedTransferItem>(scanErrors.Count + dlRes.Failures.Count);
            mergedFailures.AddRange(scanErrors);
            mergedFailures.AddRange(dlRes.Failures);
            var syncedReport = dlRes.PerformanceReport?.WithScanErrors(scanErrors.Count);
            if (syncedReport != null) LastTransferPerformanceReport = syncedReport;
            dlRes = dlRes with
            {
                Failed = dlRes.Failed + scanErrors.Count,
                Failures = mergedFailures,
                ScanErrorCount = scanErrors.Count,
                PerformanceReport = syncedReport ?? dlRes.PerformanceReport
            };
        }
        return dlRes;
    }

    internal static void RecordUnsupportedListingEntriesAsScanErrors(
        IReadOnlyList<UnsupportedRemoteEntry> unsupportedEntries,
        string currentPath,
        string localBaseDir,
        string filterFoldersCsv,
        bool insideTargetFolder,
        string siteKey,
        FtpConnectionInfo connInfo,
        string sessionId,
        List<FailedTransferItem> scanErrors,
        Action<string> log,
        bool filterEnabled = false)
    {
        if (unsupportedEntries == null || unsupportedEntries.Count == 0) return;
        foreach (var u in unsupportedEntries)
        {
            // P2-02 (v0.9.5): フォルダ抽出フィルタ有効時かつ対象フォルダ外の場合、通常ファイルと確定済みの項目のみ除外し、
            // フォルダ確定項目(IsDirectoryPrefix)およびファイル／フォルダ種別不明項目(IsTypeUnknown)は配下に抽出対象を含み得るためエラー計上する。
            if (filterEnabled && !insideTargetFolder && !u.IsDirectoryPrefix && !u.IsTypeUnknown) continue;
            string msg = $"未対応または属性取得不可のリモート項目のため取得対象から除外しました ({u.Reason}): {u.RawKey}";
            log($"[未対応項目警告] {currentPath}: {u.RawKey} ({u.Reason})");
            scanErrors.Add(new FailedTransferItem(
                new TransferJob(
                    RemotePath: "/" + u.RawKey.TrimStart('/'),
                    LocalPath: localBaseDir,
                    Size: 0,
                    IsUpload: false,
                    Kind: TransferJobKind.UnsupportedRemoteEntry,
                    LocalBaseDir: localBaseDir,
                    FilterFoldersCsv: filterFoldersCsv,
                    InsideTargetFolder: insideTargetFolder),
                ErrorMessage: msg,
                FailedAt: DateTime.Now,
                SiteKey: siteKey,
                Host: connInfo.Host,
                Port: connInfo.Port,
                User: connInfo.User,
                SessionId: sessionId));
        }
    }

    private static async Task ScanRecursiveAsync(
        DisposableConnectionHolder<IRemoteStorageClient> clientHolder,
        FtpConnectionInfo connInfo,
        FtpProfile? profile,
        FtpEncryptionMode? lockedEncryptionMode,
        string sessionId,
        string currentPath,
        bool filterEnabled,
        HashSet<string> filterSet,
        string filterFoldersCsv,
        bool insideTargetFolder,
        int depth,
        HashSet<string> visitedDirs,
        string localBaseDir,
        List<TransferJob> jobs,
        List<FailedTransferItem> scanErrors,
        List<string>? matchedFilterDirs,
        Action<string> log,
        Action<int, string> onScanProgress,
        CancellationToken ct,
        DownloadOwnershipIndex? ownershipIndex = null,
        DirectoryEntryLookupCache? dirLookupCache = null)
    {
        ct.ThrowIfCancellationRequested();

        string siteKey = BuildSiteKey(connInfo);
        if (depth > MaxScanDepth)
        {
            string msg = $"最大階層({MaxScanDepth})超過のため探索スキップ";
            log($"[探索エラー] {msg}: {currentPath}");
            scanErrors.Add(new FailedTransferItem(
                new TransferJob(currentPath, localBaseDir, 0, false, TransferJobKind.DirectoryScan, localBaseDir, filterFoldersCsv, InsideTargetFolder: insideTargetFolder),
                msg, DateTime.Now, siteKey, connInfo.Host, connInfo.Port, connInfo.User, sessionId));
            return;
        }

        string visitKey = $"{(insideTargetFolder ? "1" : "0")}:{currentPath}";
        if (!visitedDirs.Add(visitKey)) return;

        onScanProgress(jobs.Count, currentPath);

        FtpListItem[]? items = null;
        IReadOnlyList<UnsupportedRemoteEntry> unsupportedEntries = Array.Empty<UnsupportedRemoteEntry>();
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (clientHolder.Current == null)
                {
                    clientHolder.Current = CreateClient(connInfo);
                }
                if (!clientHolder.Current.IsConnected)
                {
                    await ConnectClientAsync(clientHolder.Current, connInfo, profile, ct, lockedEncryptionMode);
                }
                items = await clientHolder.Current.GetListingAllEntriesStrictAsync(
                    currentPath,
                    warnMsg => log($"[探索警告] {warnMsg}"),
                    ct);
                unsupportedEntries = clientHolder.Current.LastListingUnsupportedEntries;
                break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var authEx = FindRemoteAuthenticationException(ex);
                if (authEx != null)
                {
                    string msg = $"認証エラー: {authEx.Message}";
                    log($"[探索エラー・認証] {currentPath}: {authEx.Message}");
                    scanErrors.Add(new FailedTransferItem(
                        new TransferJob(currentPath, localBaseDir, 0, false, TransferJobKind.DirectoryScan, localBaseDir, filterFoldersCsv, InsideTargetFolder: insideTargetFolder),
                        msg, DateTime.Now, siteKey, connInfo.Host, connInfo.Port, connInfo.User, sessionId));
                    return;
                }

                var rejEx = FindRemoteProtocolRejectionException(ex);
                if (rejEx != null)
                {
                    string msg = $"{rejEx.StatusCode}: フォルダアクセス不可 ({rejEx.Message})";
                    log($"[探索エラー {rejEx.StatusCode}] {currentPath}: {rejEx.Message}");
                    scanErrors.Add(new FailedTransferItem(
                        new TransferJob(currentPath, localBaseDir, 0, false, TransferJobKind.DirectoryScan, localBaseDir, filterFoldersCsv, InsideTargetFolder: insideTargetFolder),
                        msg, DateTime.Now, siteKey, connInfo.Host, connInfo.Port, connInfo.User, sessionId));
                    return;
                }

                var ftpEx = FindFtpCommandException(ex);
                if (ftpEx?.CompletionCode == "550")
                {
                    string msg = $"550: フォルダアクセス不可 ({ftpEx.Message})";
                    log($"[探索エラー 550] {currentPath}: {ftpEx.Message}");
                    scanErrors.Add(new FailedTransferItem(
                        new TransferJob(currentPath, localBaseDir, 0, false, TransferJobKind.DirectoryScan, localBaseDir, filterFoldersCsv, InsideTargetFolder: insideTargetFolder),
                        msg, DateTime.Now, siteKey, connInfo.Host, connInfo.Port, connInfo.User, sessionId));
                    return;
                }

                if (attempt == 2)
                {
                    string msg = $"フォルダ探索失敗: {ex.Message}";
                    log($"[探索エラー] {currentPath}: {ex.Message}");
                    scanErrors.Add(new FailedTransferItem(
                        new TransferJob(currentPath, localBaseDir, 0, false, TransferJobKind.DirectoryScan, localBaseDir, filterFoldersCsv, InsideTargetFolder: insideTargetFolder),
                        msg, DateTime.Now, siteKey, connInfo.Host, connInfo.Port, connInfo.User, sessionId));
                    return;
                }

                await Task.Delay(800 * (attempt + 1), ct);
                var nextClient = CreateClient(connInfo);
                await clientHolder.ReplaceAsync(nextClient);
                try { await ConnectClientAsync(nextClient, connInfo, profile, ct, lockedEncryptionMode); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { }
            }
        }

        if (items == null) return;

        // P2-03 (v0.9.3): S3 の連続スラッシュ等を含む未対応キーを無言除外せず、未取得・失敗として集計しログへ警告する
        RecordUnsupportedListingEntriesAsScanErrors(
            unsupportedEntries,
            currentPath,
            localBaseDir,
            filterFoldersCsv,
            insideTargetFolder,
            siteKey,
            connInfo,
            sessionId,
            scanErrors,
            log,
            filterEnabled);

        foreach (var item in items)
        {
            if (item.Name is "." or "..") continue;

            if (item.Type == FtpObjectType.Directory)
            {
                string nextPath = ValidateExactRemotePath(item.FullName);
                bool directHit = filterEnabled && !insideTargetFolder && filterSet.Contains(item.Name);
                bool isMatch = insideTargetFolder || !filterEnabled || directHit;
                int beforeCount = jobs.Count;
                await ScanRecursiveAsync(
                    clientHolder,
                    connInfo,
                    profile,
                    lockedEncryptionMode,
                    sessionId,
                    nextPath,
                    filterEnabled,
                    filterSet,
                    filterFoldersCsv,
                    isMatch,
                    depth + 1,
                    visitedDirs,
                    localBaseDir,
                    jobs,
                    scanErrors,
                    matchedFilterDirs,
                    log,
                    onScanProgress,
                    ct,
                    ownershipIndex,
                    dirLookupCache);
                if (directHit && jobs.Count > beforeCount)
                {
                    matchedFilterDirs?.Add(item.Name);
                }
            }
            else if (item.Type == FtpObjectType.File)
            {
                if (!filterEnabled || insideTargetFolder)
                {
                    string remoteExact = ValidateExactRemotePath(item.FullName);
                    string resKey = BuildResourceKey(connInfo);
                    string baseLocal = BuildSafeLocalPath(localBaseDir, remoteExact, out bool transformed);
                    // P2-05 / P2-08 (v1.1.3): 共有スナップショット(ownershipIndex)と計画単位ディレクトリキャッシュ(dirLookupCache)で反復列挙を排除
                    string localPath = ownershipIndex != null
                        ? ResolveDownloadLocalPathWithOwnershipMap(
                            localBaseDir, baseLocal, remoteExact,
                            DownloadPathOwnershipMap.BuildSourceKey(resKey, ToCanonicalRemotePath(connInfo, remoteExact)),
                            transformed, ownershipIndex, dirLookupCache: dirLookupCache)
                        : ResolveDownloadLocalPathForDisk(localBaseDir, baseLocal, remoteExact, resKey, transformed);
                    jobs.Add(new TransferJob(remoteExact, localPath, item.Size, false, TransferJobKind.FileTransfer, localBaseDir, filterFoldersCsv));
                    if (jobs.Count % 50 == 0) onScanProgress(jobs.Count, currentPath);
                }
            }
        }
    }

    /// <summary>
    /// P2-03 / P2-04 / P2-06: 種類不明(IsTypeUnknown / MissingLocalPath)だったローカル対象を
    /// バックグラウンド(Task.Run)で共通の EnumerateLocalDirectoryExplicit を用いて探索・確定し、
    /// 承認画面へ表示した件数・サイズ・探索エラー数に対応する「確定済み TransferJob 一覧」をそのまま返却する。
    /// ・OperationCanceledException は絶対に握りつぶさず呼び出し元へ伝播する（承認画面を表示しない）
    /// ・承認後にフォルダを再探索しないため、承認後に追加された未確認ファイルが送信範囲へ紛れ込むことを根絶する
    /// </summary>
    internal static async Task<(List<TransferJob> ApprovedJobs, List<FailedTransferItem> ApprovedScanErrors, List<FailedTransferItem> DeferredErrors)> ResolveAndConfirmUnknownLocalTargetsCoreAsync(
        IReadOnlyList<(string LocalPath, string RemotePath)> unknownTargets,
        Func<IReadOnlyList<ResolvedUnknownLocalTargetInfo>, Task<bool>>? confirmUnknownTargetsAsync,
        string siteKey,
        FtpConnectionInfo? connInfo,
        string sessionId,
        CancellationToken ct,
        Action<int, string>? onScanProgress = null,
        Action<string>? log = null)
    {
        var approvedJobs = new List<TransferJob>();
        var approvedScanErrors = new List<FailedTransferItem>();
        var deferred = new List<FailedTransferItem>();
        if (unknownTargets.Count == 0) return (approvedJobs, approvedScanErrors, deferred);

        var (discovered, missingDeferred) = await Task.Run(() =>
        {
            var foundList = new List<(string LocalPath, string RemotePath, ResolvedUnknownLocalTargetInfo Info, List<TransferJob> Jobs, List<FailedTransferItem> Errors)>();
            var missingList = new List<FailedTransferItem>();
            var globalSeenRemote = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var (localPath, remotePath) in unknownTargets)
            {
                ct.ThrowIfCancellationRequested();

                try
                {
                    ValidateNoReparsePointFromRoot(localPath);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception secEx)
                {
                    log?.Invoke($"[セキュリティ除外] {secEx.Message}");
                    missingList.Add(new FailedTransferItem(
                        new TransferJob(remotePath, localPath, 0, true, TransferJobKind.MissingLocalPath, Path.GetDirectoryName(localPath) ?? ""),
                        secEx.Message, DateTime.Now, siteKey, connInfo?.Host ?? "", connInfo?.Port ?? 0, connInfo?.User ?? "", sessionId));
                    continue;
                }

                if (Directory.Exists(localPath))
                {
                    var dirJobs = new List<TransferJob>();
                    var dirErrors = new List<FailedTransferItem>();
                    int fileCount = 0;
                    long totalBytes = 0;
                    string cleanPrefix = ValidateExactRemotePath(remotePath).TrimEnd('/');
                    onScanProgress?.Invoke(0, localPath);
                    EnumerateLocalDirectoryExplicit(
                        localPath,
                        cleanPrefix,
                        siteKey,
                        connInfo,
                        sessionId,
                        globalSeenRemote,
                        dirJobs,
                        dirErrors,
                        log,
                        onScanProgress,
                        ct,
                        ref fileCount,
                        ref totalBytes);

                    foundList.Add((
                        localPath,
                        remotePath,
                        new ResolvedUnknownLocalTargetInfo(localPath, IsDirectory: true, fileCount, totalBytes, dirErrors.Count),
                        dirJobs,
                        dirErrors));
                }
                else if (File.Exists(localPath))
                {
                    var fileJobs = new List<TransferJob>();
                    var fileErrors = new List<FailedTransferItem>();
                    long len = 0;
                    try
                    {
                        var fi = new FileInfo(localPath);
                        len = Math.Max(0, fi.Length);
                        string exactRem = ValidateExactRemotePath(remotePath);
                        if (TryRegisterUploadDestinationOrRecordConflict(
                                globalSeenRemote, exactRem, localPath, len, Path.GetDirectoryName(localPath) ?? "", siteKey, connInfo, sessionId, fileErrors, log))
                        {
                            fileJobs.Add(new TransferJob(exactRem, localPath, len, true, TransferJobKind.FileTransfer, Path.GetDirectoryName(localPath) ?? ""));
                            onScanProgress?.Invoke(1, localPath);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                    {
                        fileErrors.Add(new FailedTransferItem(
                            new TransferJob(remotePath, localPath, 0, true, TransferJobKind.FileTransfer, Path.GetDirectoryName(localPath) ?? ""),
                            $"読み取り不可: {ex.Message}", DateTime.Now, siteKey, connInfo?.Host ?? "", connInfo?.Port ?? 0, connInfo?.User ?? "", sessionId));
                    }

                    foundList.Add((
                        localPath,
                        remotePath,
                        new ResolvedUnknownLocalTargetInfo(localPath, IsDirectory: false, fileJobs.Count, len, fileErrors.Count),
                        fileJobs,
                        fileErrors));
                }
                else
                {
                    missingList.Add(new FailedTransferItem(
                        new TransferJob(remotePath, localPath, 0, true, TransferJobKind.MissingLocalPath, Path.GetDirectoryName(localPath) ?? ""),
                        $"選択時に種類不明だったローカル対象が見つからないため転送を保留しました: {localPath}",
                        DateTime.Now, siteKey, connInfo?.Host ?? "", connInfo?.Port ?? 0, connInfo?.User ?? "", sessionId));
                }
            }

            return (foundList, missingList);
        }, ct);

        deferred.AddRange(missingDeferred);
        if (discovered.Count == 0) return (approvedJobs, approvedScanErrors, deferred);

        ct.ThrowIfCancellationRequested();

        bool userApproved = false;
        if (confirmUnknownTargetsAsync != null)
        {
            userApproved = await confirmUnknownTargetsAsync(discovered.Select(d => d.Info).ToList());
        }

        if (userApproved)
        {
            foreach (var d in discovered)
            {
                approvedJobs.AddRange(d.Jobs);
                approvedScanErrors.AddRange(d.Errors);
            }
        }
        else
        {
            foreach (var d in discovered)
            {
                string errSuffix = d.Info.ScanErrorCount > 0 ? $" / 探索エラー {d.Info.ScanErrorCount:N0} 件" : "";
                string kindDesc = d.Info.IsDirectory
                    ? $"フォルダ（配下 {d.Info.FileCount:N0} ファイル{errSuffix}）"
                    : $"通常ファイル{errSuffix}";
                deferred.Add(new FailedTransferItem(
                    new TransferJob(d.RemotePath, d.LocalPath, 0, true, TransferJobKind.MissingLocalPath, Path.GetDirectoryName(d.LocalPath) ?? ""),
                    $"選択時に種類不明だった対象が {kindDesc} として検出されましたが、送信範囲の明示承認がないため自動送信を保留しました: {d.LocalPath}",
                    DateTime.Now, siteKey, connInfo?.Host ?? "", connInfo?.Port ?? 0, connInfo?.User ?? "", sessionId));
            }
        }

        return (approvedJobs, approvedScanErrors, deferred);
    }

    public Task<TransferResult> UploadPathsAsync(
        IEnumerable<string> localPaths,
        string remoteBaseDir,
        int maxConcurrency,
        UploadOverwritePolicy? overwritePolicy,
        Action<string> log,
        Action<int, int, int, int, long> onProgress,
        CancellationToken ct,
        UploadBackupConfig? backupConfig = null,
        Action<int, int, int, string>? onBackupProgress = null,
        Action<int, string>? onScanProgress = null,
        Func<IReadOnlyList<ResolvedUnknownLocalTargetInfo>, Task<bool>>? confirmUnknownTargetsAsync = null,
        RemoteOldFileArchiveConfig? remoteArchiveConfig = null,
        UploadTransferPlanGuard? planGuard = null,
        bool enableAutoTurbo = false)
        => UploadPathsAsync(
            CaptureLocalSelectionTargets(localPaths),
            remoteBaseDir,
            maxConcurrency,
            overwritePolicy,
            log,
            onProgress,
            ct,
            backupConfig,
            onBackupProgress,
            onScanProgress,
            confirmUnknownTargetsAsync,
            remoteArchiveConfig,
            planGuard,
            enableAutoTurbo);

    public async Task<TransferResult> UploadPathsAsync(
        IEnumerable<LocalSelectionTarget> localTargets,
        string remoteBaseDir,
        int maxConcurrency,
        UploadOverwritePolicy? overwritePolicy,
        Action<string> log,
        Action<int, int, int, int, long> onProgress,
        CancellationToken ct,
        UploadBackupConfig? backupConfig = null,
        Action<int, int, int, string>? onBackupProgress = null,
        Action<int, string>? onScanProgress = null,
        Func<IReadOnlyList<ResolvedUnknownLocalTargetInfo>, Task<bool>>? confirmUnknownTargetsAsync = null,
        RemoteOldFileArchiveConfig? remoteArchiveConfig = null,
        UploadTransferPlanGuard? planGuard = null,
        bool enableAutoTurbo = false)
    {
        var connInfoSnapshot = _connInfo ?? throw new InvalidOperationException("サーバーに接続してください。");
        string sessionId = _activeSessionId;
        string siteKey = BuildSiteKey(connInfoSnapshot);

        var dedupedRawTargets = DeduplicateLocalSelectionTargets(localTargets);
        ValidateUploadGuardAndProtectionOrThrow(planGuard, remoteBaseDir, dedupedRawTargets.Select(t => t.LocalPath), backupConfig, "アップロード");
        string preCleanRemoteBase = ValidateExactRemotePath(remoteBaseDir).TrimEnd('/');
        // P1-02 / P1-03 (v1.2.4): 探索・存在確認・キャンセルの前に最上位の同一宛先競合を確定分離し、
        // 除外側が代替送信や探索キャンセル後の再試行へ混入することを構造的に根絶する。
        var (rawTargets, preTopConflicts) = PartitionApprovedUploadTopTargets(
            dedupedRawTargets, preCleanRemoteBase, siteKey, connInfoSnapshot, sessionId, log);

        // P2-06: 種類不明(IsTypeUnknown)のドラッグ＆ドロップ対象は、送信範囲が確定した段階で明示承認を取得してから探索へ進める
        var preDeferredErrors = new List<FailedTransferItem>(preTopConflicts);
        var targetList = new List<LocalSelectionTarget>();
        var unknownEntries = new List<(string LocalPath, string RemotePath)>();
        foreach (var t in rawTargets)
        {
            if (t.IsTypeUnknown)
            {
                string leaf = Path.GetFileName(t.LocalPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                string rem = string.IsNullOrWhiteSpace(leaf) ? preCleanRemoteBase : $"{preCleanRemoteBase}/{leaf}";
                unknownEntries.Add((t.LocalPath, rem));
            }
            else
            {
                targetList.Add(t);
            }
        }
        var preApprovedUnknownJobs = new List<TransferJob>();
        if (unknownEntries.Count > 0)
        {
            try
            {
                var (approvedUnknownJobs, approvedUnknownErrors, deferredUnknowns) = await ResolveAndConfirmUnknownLocalTargetsCoreAsync(
                    unknownEntries, confirmUnknownTargetsAsync, siteKey, connInfoSnapshot, sessionId, ct, onScanProgress, log);
                preApprovedUnknownJobs.AddRange(approvedUnknownJobs);
                preDeferredErrors.AddRange(approvedUnknownErrors);
                preDeferredErrors.AddRange(deferredUnknowns);
                foreach (var d in deferredUnknowns) log($"[送信保留・要確認] {d.ErrorMessage}");
            }
            catch (OperationCanceledException)
            {
                var canceledAll = rawTargets.Select(remT =>
                {
                    string remP = remT.LocalPath;
                    string leaf = Path.GetFileName(remP.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    string remTarget = string.IsNullOrWhiteSpace(leaf) ? preCleanRemoteBase : $"{preCleanRemoteBase}/{leaf}";
                    TransferJobKind cancelKind = remT.IsTypeUnknown
                        ? TransferJobKind.MissingLocalPath
                        : (remT.IsDirectory ? TransferJobKind.DirectoryScan : TransferJobKind.FileTransfer);
                    return new FailedTransferItem(
                        new TransferJob(remTarget, remP, 0, true, cancelKind, cancelKind == TransferJobKind.DirectoryScan ? remP : (Path.GetDirectoryName(remP) ?? "")),
                        "ローカル探索キャンセルにより未実行", DateTime.Now, siteKey, connInfoSnapshot.Host, connInfoSnapshot.Port, connInfoSnapshot.User, sessionId, IsCanceledIncomplete: true);
                }).ToList();
                var unkCancelReport = BuildScanCanceledPerformanceReport(connInfoSnapshot, "Upload", enableAutoTurbo, null, preDeferredErrors.Count, canceledAll.Count);
                LastTransferPerformanceReport = unkCancelReport;
                return new TransferResult(0, 0, preDeferredErrors.Count, WasCanceled: true, AuthFailed: false, preDeferredErrors, CanceledCount: canceledAll.Count, ScanErrorCount: preDeferredErrors.Count, CanceledItems: canceledAll, FatalAbortReason: "ローカル探索キャンセルにより未実行", PerformanceReport: unkCancelReport);
            }
        }
        var sessionClock = new TransferSessionClock();
        var priorPhases = new Dictionary<TransferPhaseKind, TimeSpan>();
        var localScanSw = Stopwatch.StartNew();
        var (uniqueJobs, scanErrors, scanCanceled, scanCanceledItems) = await Task.Run(() =>
        {
            var jobs = new List<TransferJob>(preApprovedUnknownJobs);
            var errors = new List<FailedTransferItem>(preDeferredErrors);
            var seenRemoteToLocal = new Dictionary<string, string>(StringComparer.Ordinal);
            var seenTopLevelRemoteToLocal = new Dictionary<string, string>(StringComparer.Ordinal);
            string cleanRemoteBase = ValidateExactRemotePath(remoteBaseDir).TrimEnd('/');
            foreach (var pj in preApprovedUnknownJobs)
            {
                if (!seenRemoteToLocal.ContainsKey(pj.RemotePath))
                    seenRemoteToLocal[pj.RemotePath] = pj.LocalPath;
                if (!seenTopLevelRemoteToLocal.ContainsKey(pj.RemotePath))
                    seenTopLevelRemoteToLocal[pj.RemotePath] = pj.LocalPath;
            }
            int currentIdx = 0;

            try
            {
                for (int pi = 0; pi < targetList.Count; pi++)
                {
                    currentIdx = pi;
                    var target = targetList[pi];
                    string path = target.LocalPath;
                    ct.ThrowIfCancellationRequested();

                    string leafName = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    string remPath = string.IsNullOrWhiteSpace(leafName) ? cleanRemoteBase : $"{cleanRemoteBase}/{leafName}";
                    TransferJobKind expectedKind = target.IsTypeUnknown
                        ? TransferJobKind.MissingLocalPath
                        : (target.IsDirectory ? TransferJobKind.DirectoryScan : TransferJobKind.FileTransfer);

                    try
                    {
                        ValidateNoReparsePointFromRoot(path);
                    }
                    catch (Exception ex)
                    {
                        log($"[セキュリティ除外] {ex.Message}");
                        var errKind = target.IsTypeUnknown
                            ? (Directory.Exists(path) ? TransferJobKind.DirectoryScan : (File.Exists(path) ? TransferJobKind.FileTransfer : TransferJobKind.MissingLocalPath))
                            : expectedKind;
                        errors.Add(new FailedTransferItem(
                            new TransferJob(remPath, path, 0, true, errKind, path),
                            ex.Message, DateTime.Now, siteKey, connInfoSnapshot.Host, connInfoSnapshot.Port, connInfoSnapshot.User, sessionId));
                        continue;
                    }

                    bool existsAsFile = File.Exists(path);
                    bool existsAsDir = Directory.Exists(path);

                    // P1-03: ユーザー選択時の種別と探索時の実体種別が矛盾している場合は送信範囲拡大を防ぐため停止
                    if (!target.IsTypeUnknown && !target.IsDirectory && existsAsDir)
                    {
                        string msg = $"選択時は通常ファイルでしたが探索時にフォルダへ変化しているため、意図しないフォルダ全体送信を防ぐ目的で停止しました: {path}";
                        log($"[種別変更ブロック] {msg}");
                        errors.Add(new FailedTransferItem(
                            new TransferJob(remPath, path, 0, true, TransferJobKind.FileTransfer, Path.GetDirectoryName(path) ?? ""),
                            msg, DateTime.Now, siteKey, connInfoSnapshot.Host, connInfoSnapshot.Port, connInfoSnapshot.User, sessionId));
                        continue;
                    }
                    if (!target.IsTypeUnknown && target.IsDirectory && existsAsFile)
                    {
                        string msg = $"選択時はフォルダでしたが探索時に通常ファイルへ変化しているため安全停止しました: {path}";
                        log($"[種別変更ブロック] {msg}");
                        errors.Add(new FailedTransferItem(
                            new TransferJob(remPath, path, 0, true, TransferJobKind.DirectoryScan, path),
                            msg, DateTime.Now, siteKey, connInfoSnapshot.Host, connInfoSnapshot.Port, connInfoSnapshot.User, sessionId));
                        continue;
                    }

                    if (existsAsFile)
                    {
                        string fileName = Path.GetFileName(path);
                        string remoteDest = $"{cleanRemoteBase}/{fileName}";
                        try
                        {
                            var fi = new FileInfo(path);
                            if (TryRegisterTopLevelUploadDestinationOrRecordConflict(
                                    seenTopLevelRemoteToLocal, remoteDest, path, isDirectory: false, fi.Length, Path.GetDirectoryName(path) ?? "", siteKey, connInfoSnapshot, sessionId, errors, log) &&
                                TryRegisterUploadDestinationOrRecordConflict(
                                    seenRemoteToLocal, remoteDest, path, fi.Length, Path.GetDirectoryName(path) ?? "", siteKey, connInfoSnapshot, sessionId, errors, log))
                            {
                                jobs.Add(new TransferJob(remoteDest, path, fi.Length, true, TransferJobKind.FileTransfer, Path.GetDirectoryName(path) ?? ""));
                                onScanProgress?.Invoke(jobs.Count, path);
                            }
                        }
                        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                        {
                            log($"[探索エラー] 読み取り不可のためスキップ: {path} ({ex.Message})");
                            errors.Add(new FailedTransferItem(
                                new TransferJob(remoteDest, path, 0, true, TransferJobKind.FileTransfer, Path.GetDirectoryName(path) ?? ""),
                                $"読み取り不可: {ex.Message}", DateTime.Now, siteKey, connInfoSnapshot.Host, connInfoSnapshot.Port, connInfoSnapshot.User, sessionId));
                        }
                    }
                    else if (existsAsDir)
                    {
                        string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        string dirName = Path.GetFileName(trimmed);
                        string remoteDirPrefix = string.IsNullOrWhiteSpace(dirName)
                            ? cleanRemoteBase
                            : $"{cleanRemoteBase}/{dirName}";

                        // P1-02 (v1.2.3): 同名フォルダの 2 番目以降は確認画面の予告どおり配下を一切送信しない
                        if (!string.IsNullOrWhiteSpace(dirName) &&
                            !TryRegisterTopLevelUploadDestinationOrRecordConflict(
                                seenTopLevelRemoteToLocal, remoteDirPrefix, path, isDirectory: true, 0, path, siteKey, connInfoSnapshot, sessionId, errors, log))
                        {
                            continue;
                        }

                        int dirFileCount = 0;
                        long dirBytes = 0;
                        onScanProgress?.Invoke(jobs.Count, path);
                        EnumerateLocalDirectoryExplicit(
                            path, remoteDirPrefix, siteKey, connInfoSnapshot, sessionId,
                            seenRemoteToLocal, jobs, errors, log, onScanProgress, ct,
                            ref dirFileCount, ref dirBytes);
                    }
                    else
                    {
                        string msg = $"送信元のローカル{(target.IsTypeUnknown ? "ファイルまたはフォルダ" : (target.IsDirectory ? "フォルダ" : "ファイル"))}が見つかりません（探索開始前に移動・削除された可能性があります）: {path}";
                        log($"[探索エラー] {msg}");
                        errors.Add(new FailedTransferItem(
                            new TransferJob(remPath, path, 0, true, expectedKind, target.IsDirectory ? path : (Path.GetDirectoryName(path) ?? "")),
                            msg, DateTime.Now, siteKey, connInfoSnapshot.Host, connInfoSnapshot.Port, connInfoSnapshot.User, sessionId));
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // P1-03 / P2-11: ローカル探索中のキャンセルでも選択時の種別を保持して未実行ジョブを返却
                var canceled = new List<FailedTransferItem>();
                for (int pi = currentIdx; pi < targetList.Count; pi++)
                {
                    var remT = targetList[pi];
                    string remP = remT.LocalPath;
                    string leaf = Path.GetFileName(remP.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    string remTarget = string.IsNullOrWhiteSpace(leaf) ? cleanRemoteBase : $"{cleanRemoteBase}/{leaf}";
                    TransferJobKind cancelKind = remT.IsTypeUnknown
                        ? (Directory.Exists(remP) ? TransferJobKind.DirectoryScan : (File.Exists(remP) ? TransferJobKind.FileTransfer : TransferJobKind.MissingLocalPath))
                        : (remT.IsDirectory ? TransferJobKind.DirectoryScan : TransferJobKind.FileTransfer);

                    long len = 0;
                    if (cancelKind == TransferJobKind.FileTransfer && File.Exists(remP))
                    {
                        try { len = new FileInfo(remP).Length; } catch { }
                    }
                    canceled.Add(new FailedTransferItem(
                        new TransferJob(remTarget, remP, len, true, cancelKind, cancelKind == TransferJobKind.DirectoryScan ? remP : (Path.GetDirectoryName(remP) ?? "")),
                        cancelKind == TransferJobKind.DirectoryScan ? "ローカル探索キャンセルにより未完了" : "ローカル探索キャンセルにより未実行",
                        DateTime.Now, siteKey, connInfoSnapshot.Host, connInfoSnapshot.Port, connInfoSnapshot.User, sessionId, IsCanceledIncomplete: true));
                }
                // currentIdx より前に探索完了済みのジョブも追加
                foreach (var j in jobs)
                {
                    if (!canceled.Any(c => c.Job.Kind == TransferJobKind.DirectoryScan && IsPathUnderDirectory(j.LocalPath, c.Job.LocalPath)) &&
                        !canceled.Any(c => string.Equals(c.Job.RemotePath, j.RemotePath, StringComparison.Ordinal)))
                    {
                        canceled.Add(new FailedTransferItem(j, "ローカル探索キャンセルにより未実行", DateTime.Now, siteKey, connInfoSnapshot.Host, connInfoSnapshot.Port, connInfoSnapshot.User, sessionId, IsCanceledIncomplete: true));
                    }
                }
                return (new List<TransferJob>(), errors, true, canceled);
            }

            return (jobs, errors, false, new List<FailedTransferItem>());
        }, CancellationToken.None);

        if (scanCanceled)
        {
            localScanSw.Stop();
            if (localScanSw.Elapsed > TimeSpan.Zero) priorPhases[TransferPhaseKind.LocalScan] = localScanSw.Elapsed;
            var localCancelReport = BuildScanCanceledPerformanceReport(connInfoSnapshot, "Upload", enableAutoTurbo, priorPhases, scanErrors.Count, scanCanceledItems.Count, sessionClock: sessionClock);
            LastTransferPerformanceReport = localCancelReport;
            return new TransferResult(0, 0, scanErrors.Count, WasCanceled: true, AuthFailed: false, scanErrors, CanceledCount: scanCanceledItems.Count, ScanErrorCount: scanErrors.Count, CanceledItems: scanCanceledItems, FatalAbortReason: "ローカル探索キャンセルにより未実行", PerformanceReport: localCancelReport);
        }

        // P2-04 (v1.1.3): 送信開始前に同一バッチ内の大文字・小文字衝突を検出・ブロック（S3 以外）
        SeparateCaseOnlyUploadCollisions(uniqueJobs, scanErrors, connInfoSnapshot.Encryption, siteKey, connInfoSnapshot, sessionId, log);

        // v1.3.1: フォルダ展開後の全個別ファイルについても作業フォルダ境界（ネストされたシンボリックリンク脱出含む）を厳密検証
        if (uniqueJobs.Count > 0 && _activeServerContext != null)
        {
            var expandedWsCheck = ServerProtectionHelper.ValidateWorkspacePaths(
                _activeServerContext, uniqueJobs.Select(j => j.LocalPath), remoteBaseDir);
            if (expandedWsCheck.IsBlocked)
            {
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"フォルダ配下の展開済みファイルに作業フォルダ範囲外の対象が含まれるためアップロードをブロックしました: {expandedWsCheck.ReasonSummary}");
            }
        }

        localScanSw.Stop();
        if (localScanSw.Elapsed > TimeSpan.Zero) priorPhases[TransferPhaseKind.LocalScan] = localScanSw.Elapsed;

        UploadBatchOptimizationContext? batchOptCtx;
        var preScanSw = Stopwatch.StartNew();
        try
        {
            batchOptCtx = uniqueJobs.Count > 1
                ? await PrepareUploadBatchOptimizationPreScanAsync(uniqueJobs, connInfoSnapshot, _negotiatedProfile, _establishedEncryptionMode, log, ct)
                : null;
            preScanSw.Stop();
            if (batchOptCtx != null && preScanSw.Elapsed > TimeSpan.Zero) priorPhases[TransferPhaseKind.ParentPreScan] = preScanSw.Elapsed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            preScanSw.Stop();
            if (uniqueJobs.Count > 1 && preScanSw.Elapsed > TimeSpan.Zero) priorPhases[TransferPhaseKind.ParentPreScan] = preScanSw.Elapsed;
            var preCancel = BuildPreTransferCanceledResult(uniqueJobs, scanErrors, backupSummary: null, "親フォルダ事前確認キャンセルにより未実行", siteKey, connInfoSnapshot, sessionId, priorPhaseDurations: priorPhases, enableAutoTurbo: enableAutoTurbo, sessionClock: sessionClock);
            LastTransferPerformanceReport = preCancel.PerformanceReport;
            return preCancel;
        }

        UploadBackupSummary? backupSummary = null;
        if (backupConfig != null && uniqueJobs.Count > 0)
        {
            var bkSw = Stopwatch.StartNew();
            backupSummary = await BackupExistingRemoteFilesBeforeUploadAsync(
                uniqueJobs, maxConcurrency, backupConfig, remoteBaseDir, log, onBackupProgress, ct, batchOptCtx: batchOptCtx, enableAutoTurbo: enableAutoTurbo);
            bkSw.Stop();
            if (bkSw.Elapsed > TimeSpan.Zero) priorPhases[TransferPhaseKind.PreUploadBackup] = bkSw.Elapsed;
            if (backupSummary.WasCanceled || backupSummary.AbortedUpload)
            {
                return await FinalizeBackupAbortedOrCanceledUploadResultAsync(
                    uniqueJobs, scanErrors, backupSummary, siteKey, connInfoSnapshot, sessionId,
                    priorPhaseDurations: priorPhases, enableAutoTurbo: enableAutoTurbo, initialWorkers: maxConcurrency,
                    onReportBuilt: r => LastTransferPerformanceReport = r, sessionClock: sessionClock).ConfigureAwait(false);
            }
        }

        log($"アップロード開始: {uniqueJobs.Count:N0} ファイル -> {remoteBaseDir}");
        var uploadRes = await ExecuteJobsAsync(uniqueJobs, maxConcurrency, skipSameSize: false, overwritePolicy, log, onProgress, ct, backupSummary: backupSummary, remoteBaseForManifest: remoteBaseDir, remoteArchiveConfig: remoteArchiveConfig, enableAutoTurbo: enableAutoTurbo, uploadBatchOptCtx: batchOptCtx, priorPhaseDurations: priorPhases, deferPerformanceReportLog: true, priorScanErrorCount: scanErrors.Count, sessionClock: sessionClock);
        if (scanErrors.Count > 0)
        {
            var mergedFailures = new List<FailedTransferItem>(scanErrors.Count + uploadRes.Failures.Count);
            mergedFailures.AddRange(scanErrors);
            mergedFailures.AddRange(uploadRes.Failures);
            uploadRes = uploadRes with
            {
                Failed = uploadRes.Failed + scanErrors.Count,
                Failures = mergedFailures,
                ScanErrorCount = scanErrors.Count
            };
        }

        return await FinalizeUploadPostTransferAsync(uploadRes, backupSummary, connInfoSnapshot, onBackupProgress, log, ct).ConfigureAwait(false);
    }

    public async Task<TransferResult> ExecutePreparedJobsAsync(
        IEnumerable<TransferJob> preparedJobs,
        int maxConcurrency,
        bool skipSameSize,
        UploadOverwritePolicy? overwritePolicy,
        Action<string> log,
        Action<int, int, int, int, long> onProgress,
        CancellationToken ct,
        UploadBackupConfig? backupConfig = null,
        Action<int, int, int, string>? onBackupProgress = null,
        string? localBaseRootDir = null,
        string? remoteBaseForManifest = null,
        IReadOnlyList<FailedTransferItem>? priorScanErrors = null,
        RemoteOldFileArchiveConfig? remoteArchiveConfig = null,
        UploadTransferPlanGuard? planGuard = null,
        bool enableAutoTurbo = false)
    {
        var connInfoSnapshot = _connInfo ?? throw new InvalidOperationException("サーバーに接続してください。");
        var list = preparedJobs.ToList();
        var uploadCheckJobs = list.Where(j => j.IsUpload).ToList();
        if (uploadCheckJobs.Count > 0)
            ValidateUploadGuardAndProtectionOrThrow(planGuard, remoteBaseForManifest ?? "/", uploadCheckJobs.Select(j => j.LocalPath), backupConfig, "プレビューからのアップロード");
        var sessionClock = new TransferSessionClock();
        var priorPhases = new Dictionary<TransferPhaseKind, TimeSpan>();
        var jobBuildSw = Stopwatch.StartNew();
        var scanErrList = priorScanErrors != null ? new List<FailedTransferItem>(priorScanErrors) : new List<FailedTransferItem>();
        SeparateCaseOnlyUploadCollisions(list, scanErrList, connInfoSnapshot.Encryption, BuildSiteKey(connInfoSnapshot), connInfoSnapshot, _activeSessionId, log);
        jobBuildSw.Stop();
        if (jobBuildSw.Elapsed > TimeSpan.Zero) priorPhases[TransferPhaseKind.JobBuild] = jobBuildSw.Elapsed;

        var uploadJobsForOpt = list.Where(j => j.IsUpload).ToList();
        UploadBatchOptimizationContext? batchOptCtx;
        var preScanSw = Stopwatch.StartNew();
        try
        {
            batchOptCtx = uploadJobsForOpt.Count > 1
                ? await PrepareUploadBatchOptimizationPreScanAsync(uploadJobsForOpt, connInfoSnapshot, _negotiatedProfile, _establishedEncryptionMode, log, ct)
                : null;
            preScanSw.Stop();
            if (batchOptCtx != null && preScanSw.Elapsed > TimeSpan.Zero) priorPhases[TransferPhaseKind.ParentPreScan] = preScanSw.Elapsed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            preScanSw.Stop();
            if (uploadJobsForOpt.Count > 1 && preScanSw.Elapsed > TimeSpan.Zero) priorPhases[TransferPhaseKind.ParentPreScan] = preScanSw.Elapsed;
            var preCancel = BuildPreTransferCanceledResult(list, scanErrList, backupSummary: null, "親フォルダ事前確認キャンセルにより未実行", BuildSiteKey(connInfoSnapshot), connInfoSnapshot, _activeSessionId, priorPhaseDurations: priorPhases, enableAutoTurbo: enableAutoTurbo, sessionClock: sessionClock);
            LastTransferPerformanceReport = preCancel.PerformanceReport;
            return preCancel;
        }

        UploadBackupSummary? backupSummary = null;
        if (backupConfig != null)
        {
            var uploadJobs = uploadJobsForOpt;
            if (uploadJobs.Count > 0)
            {
                var bkSw = Stopwatch.StartNew();
                backupSummary = await BackupExistingRemoteFilesBeforeUploadAsync(
                    uploadJobs, maxConcurrency, backupConfig, remoteBaseForManifest ?? "/", log, onBackupProgress, ct, batchOptCtx: batchOptCtx, enableAutoTurbo: enableAutoTurbo);
                bkSw.Stop();
                if (bkSw.Elapsed > TimeSpan.Zero) priorPhases[TransferPhaseKind.PreUploadBackup] = bkSw.Elapsed;
                if (backupSummary.WasCanceled || backupSummary.AbortedUpload)
                {
                    return await FinalizeBackupAbortedOrCanceledUploadResultAsync(
                        list, scanErrList, backupSummary, BuildSiteKey(connInfoSnapshot), connInfoSnapshot, _activeSessionId,
                        priorPhaseDurations: priorPhases, enableAutoTurbo: enableAutoTurbo, initialWorkers: maxConcurrency,
                        onReportBuilt: r => LastTransferPerformanceReport = r, sessionClock: sessionClock).ConfigureAwait(false);
                }
            }
        }

        log($"プレビュー済みジョブの転送を開始: {list.Count:N0} ファイル");
        var res = await ExecuteJobsAsync(list, maxConcurrency, skipSameSize, overwritePolicy, log, onProgress, ct, localBaseRootDir, backupSummary, remoteBaseForManifest, remoteArchiveConfig, enableAutoTurbo: enableAutoTurbo, uploadBatchOptCtx: batchOptCtx, priorPhaseDurations: priorPhases, deferPerformanceReportLog: true, priorScanErrorCount: scanErrList.Count, sessionClock: sessionClock);
        if (scanErrList.Count > 0)
        {
            var merged = new List<FailedTransferItem>(scanErrList.Count + res.Failures.Count);
            merged.AddRange(scanErrList);
            merged.AddRange(res.Failures);
            res = res with
            {
                Failed = res.Failed + scanErrList.Count,
                Failures = merged,
                ScanErrorCount = scanErrList.Count
            };
        }

        return await FinalizeUploadPostTransferAsync(res, backupSummary, connInfoSnapshot, onBackupProgress, log, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// P1-01 / P2-09 / P2-14: エンジン内部でもサイト識別キー（大文字小文字区別ユーザー名＋暗号化方式）を厳密検証し、
    /// DirectoryScan 種別の失敗ジョブはフォルダ探索から正しくやり直す。
    /// </summary>
    /// <summary>
    /// P1-02: 探索開始前に消失して種類不明(MissingLocalPath)として記録されたローカルパスのみ、
    /// 再試行時にフォルダとして復元されていた場合に DirectoryScan へ昇格して再探索可能にする。
    /// 元々通常ファイル(FileTransfer)として選択されたジョブは、同名フォルダに変化していても絶対に DirectoryScan へ昇格しない。
    /// </summary>
    internal static (List<FailedTransferItem> FileItems, List<FailedTransferItem> DirScanItems) PartitionRetryItems(
        IReadOnlyList<FailedTransferItem> itemsToRetry)
    {
        var (files, dirs, _) = PartitionRetryItemsWithUnsupported(itemsToRetry);
        return (files, dirs);
    }

    /// <summary>
    /// P2-01 (v0.9.4): 未対応リモート項目(UnsupportedRemoteEntry)を通常のファイル／フォルダ再探索対象から
    /// 厳密に分離し、再試行時のパス正規化(例: /data// -> /data)による別フォルダへの誤再探索を完全に防止する。
    /// </summary>
    /// <summary>
    /// P2-03 (v1.2.4): 一括再試行の完了後、再送対象から除外して保持していた非再試行項目
    /// （UploadConflict / UnsupportedRemoteEntry）を再試行結果の失敗・キャンセル一覧へ確実に合流保持する。
    /// </summary>
    public static List<FailedTransferItem> MergePreservedNonRetryableAfterRetry(
        IReadOnlyList<FailedTransferItem> preservedNonRetryable,
        IReadOnlyList<FailedTransferItem>? retryFailures,
        IReadOnlyList<FailedTransferItem>? retryCanceledItems = null)
    {
        var merged = new List<FailedTransferItem>();
        var seen = new HashSet<(string Remote, string Local, TransferJobKind Kind)>();

        void AddUnique(IEnumerable<FailedTransferItem>? items)
        {
            if (items == null) return;
            foreach (var it in items)
            {
                var key = (it.Job.RemotePath ?? "", it.Job.LocalPath ?? "", it.Job.Kind);
                if (seen.Add(key))
                {
                    merged.Add(it);
                }
            }
        }

        AddUnique(retryFailures);
        AddUnique(retryCanceledItems);
        AddUnique(preservedNonRetryable);
        return merged;
    }

    internal static (List<FailedTransferItem> FileItems, List<FailedTransferItem> DirScanItems, List<FailedTransferItem> UnsupportedItems) PartitionRetryItemsWithUnsupported(
        IReadOnlyList<FailedTransferItem> itemsToRetry)
    {
        var fileItems = new List<FailedTransferItem>();
        var dirScanItems = new List<FailedTransferItem>();
        var unsupportedItems = new List<FailedTransferItem>();

        foreach (var item in itemsToRetry)
        {
            if (item.Job.Kind is TransferJobKind.UnsupportedRemoteEntry or TransferJobKind.UploadConflict)
            {
                unsupportedItems.Add(item);
            }
            else if (item.Job.Kind == TransferJobKind.DirectoryScan)
            {
                dirScanItems.Add(item);
            }
            else if (item.Job.IsUpload && item.Job.Kind == TransferJobKind.MissingLocalPath && Directory.Exists(item.Job.LocalPath))
            {
                dirScanItems.Add(item with { Job = item.Job with { Kind = TransferJobKind.DirectoryScan } });
            }
            else if (item.Job.IsUpload && item.Job.Kind == TransferJobKind.MissingLocalPath && File.Exists(item.Job.LocalPath))
            {
                fileItems.Add(item with { Job = item.Job with { Kind = TransferJobKind.FileTransfer } });
            }
            else
            {
                fileItems.Add(item);
            }
        }

        return (fileItems, dirScanItems, unsupportedItems);
    }

    internal static void ValidateUploadSourceFilePath(string localPath)
    {
        if (Directory.Exists(localPath))
        {
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"当初は通常ファイルとして選択された送信元パスが現在はフォルダに変化しているため、意図しないフォルダ全体送信を防ぐ目的で再試行を停止しました: {localPath}");
        }
        if (!File.Exists(localPath))
        {
            throw new FileNotFoundException($"送信元ローカルファイルが見つかりません: {localPath}", localPath);
        }
    }

    public async Task<TransferResult> RetryFailedItemsAsync(
        IReadOnlyList<FailedTransferItem> itemsToRetry,
        int maxConcurrency,
        bool skipSameSize,
        UploadOverwritePolicy? overwritePolicy,
        Action<string> log,
        Action<int, int, int, int, long> onProgress,
        CancellationToken ct,
        UploadBackupConfig? backupConfig = null,
        Action<int, int, int, string>? onBackupProgress = null,
        Action<int, string>? onScanProgress = null,
        string? localBaseRootDir = null,
        string? remoteBaseForManifest = null,
        Func<IReadOnlyList<ResolvedUnknownLocalTargetInfo>, Task<bool>>? confirmUnknownTargetsAsync = null,
        RemoteOldFileArchiveConfig? remoteArchiveConfig = null,
        UploadTransferPlanGuard? planGuard = null,
        bool enableAutoTurbo = false)
    {
        var connInfoSnapshot = _connInfo ?? throw new InvalidOperationException("サーバーに接続してください。");
        string activeSiteKey = ActiveSiteKey;
        var retryUploadItems = itemsToRetry.Where(f => f.Job.IsUpload && f.Job.Kind is not (TransferJobKind.UnsupportedRemoteEntry or TransferJobKind.UploadConflict)).ToList();
        if (retryUploadItems.Count > 0)
        {
            var actualRetryRemoteDirs = ServerProtectionHelper.ExtractDistinctRemoteDestinationDirectories(retryUploadItems.Select(f => f.Job));
            ValidateUploadGuardAndProtectionMultiRemoteOrThrow(
                planGuard,
                actualRetryRemoteDirs,
                retryUploadItems.Select(f => f.Job.LocalPath),
                backupConfig,
                "失敗アップロードの再試行");
        }

        // P1-01: 空 SiteKey および接続先不一致ジョブをエンジン層で確実に拒否
        foreach (var item in itemsToRetry)
        {
            if (string.IsNullOrWhiteSpace(item.SiteKey) ||
                !string.Equals(item.SiteKey, activeSiteKey, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"接続先サイトが一致しない失敗ジョブの再試行をブロックしました (元: {item.SiteKey} / 現在: {activeSiteKey})。");
            }
        }

        var expandedJobs = new List<TransferJob>();
        var scanErrors = new List<FailedTransferItem>();

        // P2-06: MissingLocalPath(種類不明だった対象)が再試行時に復帰していた場合も、無確認でフォルダ送信せず明示承認を取得する
        var confirmedRetryItems = new List<FailedTransferItem>();
        var unknownMissingRetryItems = new List<FailedTransferItem>();
        foreach (var item in itemsToRetry)
        {
            if (item.Job.IsUpload && item.Job.Kind == TransferJobKind.MissingLocalPath)
            {
                unknownMissingRetryItems.Add(item);
            }
            else
            {
                confirmedRetryItems.Add(item);
            }
        }

        if (unknownMissingRetryItems.Count > 0)
        {
            var unknownInputs = unknownMissingRetryItems.Select(x => (x.Job.LocalPath, x.Job.RemotePath)).ToList();
            try
            {
                var (approvedUnknownJobs, approvedUnknownErrors, deferredUnknowns) = await ResolveAndConfirmUnknownLocalTargetsCoreAsync(
                    unknownInputs, confirmUnknownTargetsAsync, activeSiteKey, connInfoSnapshot, _activeSessionId, ct, onScanProgress, log);
                expandedJobs.AddRange(approvedUnknownJobs);
                scanErrors.AddRange(approvedUnknownErrors);
                scanErrors.AddRange(deferredUnknowns);
                foreach (var d in deferredUnknowns) log($"[再試行保留・要確認] {d.ErrorMessage}");
            }
            catch (OperationCanceledException)
            {
                var canceledAll = itemsToRetry.Select(it => it with { IsCanceledIncomplete = true, FailedAt = DateTime.Now }).ToList();
                return new TransferResult(0, 0, 0, WasCanceled: true, AuthFailed: false, new List<FailedTransferItem>(), CanceledCount: canceledAll.Count, ScanErrorCount: 0, CanceledItems: canceledAll);
            }
        }

        var (fileItems, dirScanItems, unsupportedRetryItems) = PartitionRetryItemsWithUnsupported(confirmedRetryItems);
        foreach (var uItem in unsupportedRetryItems)
        {
            log($"[再試行除外・未対応項目] 自動再試行対象外のためそのまま保持しました: {uItem.Job.RemotePath}");
            scanErrors.Add(uItem with { FailedAt = DateTime.Now });
        }
        string retryResourceKey = BuildResourceKey(connInfoSnapshot);
        DownloadOwnershipIndex? retryOwnershipIndex = itemsToRetry.Any(i => !i.Job.IsUpload)
            ? DownloadPathOwnershipMap.LoadSnapshotIndexStrict()
            : null;
        var retryDirLookupCache = new DirectoryEntryLookupCache();

        foreach (var fi in fileItems) expandedJobs.Add(fi.Job);

        // P2-09 / P2-10 / P2-11: DirectoryScan 失敗ジョブは元の InsideTargetFolder 状態を引き継いでフォルダ探索から再実行
        if (dirScanItems.Count > 0)
        {
            var seenUploadRemote = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var ej in expandedJobs.Where(j => j.IsUpload))
            {
                if (!seenUploadRemote.ContainsKey(ej.RemotePath))
                    seenUploadRemote[ej.RemotePath] = ej.LocalPath;
            }
            var visitedRemoteDirs = new HashSet<string>(StringComparer.Ordinal);
            await using var scanHolder = new DisposableConnectionHolder<IRemoteStorageClient>();
            int currentDirIdx = 0;
            try
            {
                for (int dIdx = 0; dIdx < dirScanItems.Count; dIdx++)
                {
                    currentDirIdx = dIdx;
                    var di = dirScanItems[dIdx];
                    ct.ThrowIfCancellationRequested();
                    if (di.Job.IsUpload)
                    {
                        // P2-10: ローカルフォルダの再探索をバックグラウンドスレッドへ逃がし、UI 応答性とキャンセル操作を維持
                        string localDirPath = di.Job.LocalPath;
                        string remoteDirPrefix = ValidateExactRemotePath(di.Job.RemotePath).TrimEnd('/');
                        await Task.Run(() =>
                        {
                            ct.ThrowIfCancellationRequested();
                            if (!Directory.Exists(localDirPath))
                            {
                                scanErrors.Add(di with { ErrorMessage = $"再探索対象のローカルフォルダが見つかりません: {localDirPath}", FailedAt = DateTime.Now });
                                return;
                            }
                            int cnt = 0;
                            long bytes = 0;
                            EnumerateLocalDirectoryExplicit(
                                localDirPath,
                                remoteDirPrefix,
                                activeSiteKey,
                                connInfoSnapshot,
                                _activeSessionId,
                                seenUploadRemote,
                                expandedJobs,
                                scanErrors,
                                log,
                                onScanProgress,
                                ct,
                                ref cnt,
                                ref bytes);
                        }, ct);
                    }
                    else
                    {
                        scanHolder.Current ??= CreateClient(connInfoSnapshot);
                        if (!scanHolder.Current.IsConnected)
                        {
                            await ConnectClientAsync(scanHolder.Current, connInfoSnapshot, _negotiatedProfile, ct, _establishedEncryptionMode);
                        }
                        string effectiveLocalBase = !string.IsNullOrWhiteSpace(di.Job.LocalBaseDir)
                            ? di.Job.LocalBaseDir
                            : (localBaseRootDir ?? di.Job.LocalPath);
                        var filterSet = ParseFilterFolderNames(di.Job.FilterFoldersCsv);
                        bool filterEnabled = filterSet.Count > 0;
                        bool restoredInside = !filterEnabled || di.Job.InsideTargetFolder;
                        await ScanRecursiveAsync(
                            scanHolder,
                            connInfoSnapshot,
                            _negotiatedProfile,
                            _establishedEncryptionMode,
                            _activeSessionId,
                            ValidateExactRemotePath(di.Job.RemotePath),
                            filterEnabled,
                            filterSet,
                            di.Job.FilterFoldersCsv,
                            insideTargetFolder: restoredInside,
                            depth: 0,
                            visitedRemoteDirs,
                            effectiveLocalBase,
                            expandedJobs,
                            scanErrors,
                            matchedFilterDirs: null,
                            log,
                            onScanProgress ?? ((_, _) => { }),
                            ct,
                            retryOwnershipIndex,
                            retryDirLookupCache);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // P2-11: 再探索キャンセル時も未実行ファイルジョブ＋未完了フォルダジョブをすべて保持して返す
                var canceled = new List<FailedTransferItem>(fileItems);
                for (int dIdx = currentDirIdx; dIdx < dirScanItems.Count; dIdx++)
                {
                    canceled.Add(dirScanItems[dIdx] with { IsCanceledIncomplete = true, FailedAt = DateTime.Now });
                }
                foreach (var j in expandedJobs)
                {
                    if (!canceled.Any(c => string.Equals(c.Job.RemotePath, j.RemotePath, StringComparison.Ordinal) && c.Job.Kind == j.Kind))
                    {
                        canceled.Add(new FailedTransferItem(j, "再探索キャンセルにより未実行", DateTime.Now, activeSiteKey, connInfoSnapshot.Host, connInfoSnapshot.Port, connInfoSnapshot.User, _activeSessionId, IsCanceledIncomplete: true));
                    }
                }
                return new TransferResult(0, 0, scanErrors.Count, WasCanceled: true, AuthFailed: false, scanErrors, CanceledCount: canceled.Count, ScanErrorCount: scanErrors.Count, CanceledItems: canceled);
            }
        }

        // ダウンロードジョブの衝突解決およびアップロードジョブの大小文字衝突検証
        var dlJobs = DeduplicateAndResolveDownloadCollisions(expandedJobs.Where(j => !j.IsUpload).ToList(), log, retryResourceKey, retryOwnershipIndex, connInfoSnapshot, retryDirLookupCache);
        var upJobs = expandedJobs.Where(j => j.IsUpload).ToList();
        // P2-01 (v1.1.4): 再試行でもバックアップ・送信に入る前に同一バッチ内の大小文字アップロード衝突を検出・ブロックする
        SeparateCaseOnlyUploadCollisions(upJobs, scanErrors, connInfoSnapshot.Encryption, activeSiteKey, connInfoSnapshot, _activeSessionId, log);
        // P1-01 (v1.3.2): 展開後の全再試行アップロードジョブについても実転送先と実送信元の作業フォルダ境界を厳密検証
        if (upJobs.Count > 0 && _activeServerContext != null)
        {
            var expandedRemoteDirs = ServerProtectionHelper.ExtractDistinctRemoteDestinationDirectories(upJobs);
            var expandedWsCheck = ServerProtectionHelper.ValidateWorkspacePaths(
                _activeServerContext, upJobs.Select(j => j.LocalPath), expandedRemoteDirs);
            if (expandedWsCheck.IsBlocked)
            {
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"再試行対象に作業フォルダまたはリモート起点範囲外のファイルが含まれるためブロックしました: {expandedWsCheck.ReasonSummary}");
            }
        }
        var finalJobs = new List<TransferJob>(upJobs.Count + dlJobs.Count);
        finalJobs.AddRange(upJobs);
        finalJobs.AddRange(dlJobs);

        var sessionClock = new TransferSessionClock();
        var priorPhases = new Dictionary<TransferPhaseKind, TimeSpan>();
        UploadBatchOptimizationContext? batchOptCtx;
        var preScanSw = Stopwatch.StartNew();
        try
        {
            batchOptCtx = upJobs.Count > 1
                ? await PrepareUploadBatchOptimizationPreScanAsync(upJobs, connInfoSnapshot, _negotiatedProfile, _establishedEncryptionMode, log, ct)
                : null;
            preScanSw.Stop();
            if (batchOptCtx != null && preScanSw.Elapsed > TimeSpan.Zero) priorPhases[TransferPhaseKind.ParentPreScan] = preScanSw.Elapsed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            preScanSw.Stop();
            if (upJobs.Count > 1 && preScanSw.Elapsed > TimeSpan.Zero) priorPhases[TransferPhaseKind.ParentPreScan] = preScanSw.Elapsed;
            var preCancel = BuildPreTransferCanceledResult(finalJobs, scanErrors, backupSummary: null, "親フォルダ事前確認キャンセルにより未実行", activeSiteKey, connInfoSnapshot, _activeSessionId, priorPhaseDurations: priorPhases, enableAutoTurbo: enableAutoTurbo, sessionClock: sessionClock);
            LastTransferPerformanceReport = preCancel.PerformanceReport;
            return preCancel;
        }

        UploadBackupSummary? backupSummary = null;
        if (backupConfig != null && upJobs.Count > 0)
        {
            var bkSw = Stopwatch.StartNew();
            backupSummary = await BackupExistingRemoteFilesBeforeUploadAsync(
                upJobs, maxConcurrency, backupConfig, remoteBaseForManifest ?? "/", log, onBackupProgress, ct, batchOptCtx: batchOptCtx, enableAutoTurbo: enableAutoTurbo);
            bkSw.Stop();
            if (bkSw.Elapsed > TimeSpan.Zero) priorPhases[TransferPhaseKind.PreUploadBackup] = bkSw.Elapsed;
            if (backupSummary.WasCanceled || backupSummary.AbortedUpload)
            {
                return await FinalizeBackupAbortedOrCanceledUploadResultAsync(
                    finalJobs, scanErrors, backupSummary, activeSiteKey, connInfoSnapshot, _activeSessionId,
                    priorPhaseDurations: priorPhases, enableAutoTurbo: enableAutoTurbo, initialWorkers: maxConcurrency,
                    onReportBuilt: r => LastTransferPerformanceReport = r, sessionClock: sessionClock).ConfigureAwait(false);
            }
        }

        log($"失敗／未完了ジョブの再試行を開始: {finalJobs.Count:N0} ファイル (再探索エラー: {scanErrors.Count:N0} 件)");
        var res = await ExecuteJobsAsync(finalJobs, maxConcurrency, skipSameSize, overwritePolicy, log, onProgress, ct, localBaseRootDir, backupSummary, remoteBaseForManifest, remoteArchiveConfig, enableAutoTurbo: enableAutoTurbo, uploadBatchOptCtx: batchOptCtx, priorPhaseDurations: priorPhases, deferPerformanceReportLog: true, priorScanErrorCount: scanErrors.Count, sessionClock: sessionClock);
        if (scanErrors.Count > 0)
        {
            var merged = new List<FailedTransferItem>(scanErrors.Count + res.Failures.Count);
            merged.AddRange(scanErrors);
            merged.AddRange(res.Failures);
            res = res with
            {
                Failed = res.Failed + scanErrors.Count,
                Failures = merged,
                ScanErrorCount = scanErrors.Count
            };
        }

        return await FinalizeUploadPostTransferAsync(res, backupSummary, connInfoSnapshot, onBackupProgress, log, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// P1-03: 厳密な3状態リモート存在確認。
    /// ・FileExists == true なら Exists
    /// ・FileExists == false でも 550 や SIZE 非対応で誤判定せず、最も近い既存の親ディレクトリ一覧を取得して
    ///   対象名（または中間フォルダ名）が存在しないことを確定できた場合のみ NotFound を返す。
    /// ・一覧取得不能／権限不足／通信異常など確定できない場合はすべて Unknown（安全側停止）とする。
    /// </summary>
    /// <summary>
    /// P2-03 (v1.6.0): 事前バックアップ中のキャンセル・認証失敗・セキュリティ検証拒否・異常終了を共通集約し、
    /// TransferResult の全安全停止フィールド（SecurityRejected / FatalAbortReason / UnexpectedWorkerExceptionCount）を引き継ぐとともに、
    /// 保存可能なバックアップディレクトリが存在する場合は transfer_result.json を確実に記録する。
    /// </summary>
    /// <summary>
    /// P2-05 (v1.6.2): アップロード系全エントリポイント共通の最終確定処理。
    /// BackupReconciliation を計測統合したうえで、画面ログ・LastTransferPerformanceReport・TransferResult・
    /// transfer_result.json のすべてへ完全に一致する単一の確定性能レポートを反映し、ResultSave 工程も計測する。
    /// </summary>
    internal static TransferPerformanceReport BuildScanCanceledPerformanceReport(
        FtpConnectionInfo connInfo,
        string direction,
        bool enableAutoTurbo,
        IReadOnlyDictionary<TransferPhaseKind, TimeSpan>? priorPhaseDurations,
        int scanErrorCount,
        int canceledCount,
        TransferSessionClock? sessionClock = null)
    {
        var mon = new TransferPerformanceMonitor(
            protocolName: connInfo.Encryption.ToString(),
            direction: direction,
            autoTurboEnabled: enableAutoTurbo,
            backupEnabled: false,
            totalJobs: scanErrorCount + canceledCount,
            initialWorkers: TransferConcurrencyPolicy.DefaultWorkers,
            elapsedProvider: sessionClock == null ? () => TimeSpan.Zero : null,
            sessionClock: sessionClock);
        mon.AddPriorPhaseDurations(priorPhaseDurations);
        return mon.BuildFinalReport(
            finalTargetWorkers: TransferConcurrencyPolicy.DefaultWorkers,
            completedOverride: 0,
            skippedOverride: 0,
            failedOverride: 0,
            transferredBytesOverride: 0,
            maxActiveWorkersOverride: 0,
            canceledOverride: canceledCount,
            scanErrorCount: scanErrorCount);
    }

    /// <summary>
    /// P2-05 (v1.6.3): BackupReconciliation 完了時点で TransferPerformanceReport を単一の不変確定値へ凍結し、
    /// transfer_result.json・画面ログ・LastTransferPerformanceReport・TransferResult のすべてへ完全一致した値を出力する。
    /// メタデータ保存自身の所要時間はレポートを事後改変せず別枠ログ（詳細ログ ON 時）に留める。
    /// </summary>
    private async Task<TransferResult> FinalizeUploadPostTransferAsync(
        TransferResult transferRes,
        UploadBackupSummary? backupSummary,
        FtpConnectionInfo connInfo,
        Action<int, int, int, string>? onBackupProgress,
        Action<string> log,
        CancellationToken ct)
    {
        var reconSw = Stopwatch.StartNew();
        backupSummary = await ReconcileBackupSummaryWithLiveFilesAsync(backupSummary, ct, onBackupProgress, log).ConfigureAwait(false);
        reconSw.Stop();

        var finalRes = ApplyPostUploadBackupReconciliationResult(transferRes, backupSummary);
        var report = finalRes.PerformanceReport;
        if (report != null && backupSummary is { Enabled: true } && reconSw.Elapsed > TimeSpan.Zero)
        {
            report = report.WithPostPhaseDuration(TransferPhaseKind.BackupReconciliation, reconSw.Elapsed);
        }
        if (report != null && finalRes.ScanErrorCount > 0)
        {
            report = report.WithScanErrors(finalRes.ScanErrorCount);
        }
        if (report != null)
        {
            finalRes = finalRes with { PerformanceReport = report };
            LastTransferPerformanceReport = report;
        }

        if (backupSummary != null)
        {
            var finalSummary = backupSummary;
            var saveSw = Stopwatch.StartNew();
            await Task.Run(() => WriteTransferResultMetadata(finalSummary, finalRes, connInfo), CancellationToken.None).ConfigureAwait(false);
            saveSw.Stop();
            if (EnableDetailedPerformanceLog)
            {
                log($"[結果保存完了] transfer_result.json ({saveSw.Elapsed.TotalMilliseconds:0}ms)");
            }
        }

        if (report != null && report.TotalJobs > 0)
        {
            log(report.FormatTextReport(LocalizationManager.T));
        }

        return finalRes;
    }

    internal static async Task<TransferResult> FinalizeBackupAbortedOrCanceledUploadResultAsync(
        IReadOnlyList<TransferJob> unexecutedJobs,
        IReadOnlyList<FailedTransferItem> priorScanErrors,
        UploadBackupSummary backupSummary,
        string siteKey,
        FtpConnectionInfo connInfo,
        string sessionId,
        IReadOnlyDictionary<TransferPhaseKind, TimeSpan>? priorPhaseDurations = null,
        bool enableAutoTurbo = false,
        int initialWorkers = TransferConcurrencyPolicy.DefaultWorkers,
        Action<TransferPerformanceReport>? onReportBuilt = null,
        TransferSessionClock? sessionClock = null)
    {
        TransferResult result;
        var scanErrCopy = new List<FailedTransferItem>(priorScanErrors);
        if (backupSummary.WasCanceled)
        {
            var canceledAll = unexecutedJobs.Select(j => new FailedTransferItem(
                j, "事前バックアップキャンセルにより未実行", DateTime.Now, siteKey, connInfo.Host, connInfo.Port, connInfo.User, sessionId, IsCanceledIncomplete: true)).ToList();
            result = new TransferResult(
                Completed: 0,
                Skipped: 0,
                Failed: scanErrCopy.Count,
                WasCanceled: true,
                AuthFailed: false,
                Failures: scanErrCopy,
                BackupSummary: backupSummary,
                CanceledCount: canceledAll.Count,
                ScanErrorCount: scanErrCopy.Count,
                CanceledItems: canceledAll,
                SecurityRejected: false,
                FatalAbortReason: backupSummary.AbortReason,
                UnexpectedWorkerExceptionCount: backupSummary.UnexpectedWorkerExceptionCount);
        }
        else
        {
            var merged = BuildAbortedBackupRetryItems(unexecutedJobs, scanErrCopy, backupSummary.AbortReason, connInfo, sessionId);
            result = new TransferResult(
                Completed: 0,
                Skipped: 0,
                Failed: merged.Count,
                WasCanceled: false,
                AuthFailed: backupSummary.AuthFailed,
                Failures: merged,
                BackupSummary: backupSummary,
                CanceledCount: 0,
                ScanErrorCount: scanErrCopy.Count,
                CanceledItems: null,
                SecurityRejected: backupSummary.SecurityRejected,
                FatalAbortReason: backupSummary.AbortReason,
                UnexpectedWorkerExceptionCount: backupSummary.UnexpectedWorkerExceptionCount);
        }

        var abortMon = new TransferPerformanceMonitor(
            protocolName: connInfo.Encryption.ToString(),
            direction: "Upload",
            autoTurboEnabled: enableAutoTurbo,
            backupEnabled: backupSummary.Enabled,
            totalJobs: unexecutedJobs.Count,
            initialWorkers: Math.Max(1, initialWorkers),
            elapsedProvider: sessionClock == null ? () => TimeSpan.Zero : null,
            sessionClock: sessionClock);
        abortMon.AddPriorPhaseDurations(priorPhaseDurations);
        int nonScanFailed = Math.Max(0, result.Failed - result.ScanErrorCount);
        var abortReport = abortMon.BuildFinalReport(
            finalTargetWorkers: Math.Max(1, initialWorkers),
            completedOverride: 0,
            skippedOverride: 0,
            failedOverride: nonScanFailed,
            transferredBytesOverride: 0,
            maxActiveWorkersOverride: 0,
            canceledOverride: result.CanceledCount,
            scanErrorCount: result.ScanErrorCount,
            backupPerformanceReport: backupSummary.PerformanceReport);
        result = result with { PerformanceReport = abortReport };

        if (!string.IsNullOrWhiteSpace(backupSummary.SnapshotDirectory) && Directory.Exists(backupSummary.SnapshotDirectory))
        {
            await Task.Run(() => WriteTransferResultMetadata(backupSummary, result, connInfo), CancellationToken.None).ConfigureAwait(false);
        }
        onReportBuilt?.Invoke(abortReport);
        return result;
    }

    internal static List<FailedTransferItem> BuildAbortedBackupRetryItems(
        IReadOnlyList<TransferJob> unexecutedJobs,
        IReadOnlyList<FailedTransferItem> scanErrors,
        string? abortReason,
        FtpConnectionInfo connInfo,
        string sessionId)
    {
        string siteKey = BuildSiteKey(connInfo);
        string reason = $"事前バックアップ失敗により未実行: {abortReason ?? "不明なエラー"}";
        var merged = new List<FailedTransferItem>(scanErrors.Count + unexecutedJobs.Count);
        merged.AddRange(scanErrors);
        foreach (var j in unexecutedJobs)
        {
            merged.Add(new FailedTransferItem(
                j, reason, DateTime.Now, siteKey, connInfo.Host, connInfo.Port, connInfo.User, sessionId));
        }
        return merged;
    }

    private static Task<RemoteFileExistence> CheckRemoteItemExistsThreeStateAsync(
        IRemoteStorageClient client,
        string remotePath,
        CancellationToken ct,
        bool isManagedInternalTempFile = false)
        => client.CheckItemExistsThreeStateAsync(remotePath, isManagedInternalTempFile, ct);

    internal static async Task<RemoteFileExistence> CheckRemoteItemExistsThreeStateFtpAsync(
        AsyncFtpClient client,
        string remotePath,
        CancellationToken ct,
        bool isManagedInternalTempFile = false)
    {
        try
        {
            if (await client.DirectoryExists(remotePath, ct))
            {
                return RemoteFileExistence.Exists;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return RemoteFileExistence.Unknown;
        }

        var fileCheck = await CheckRemoteFileExistsThreeStateFtpAsync(client, remotePath, ct, isManagedInternalTempFile);
        return fileCheck == RemoteFileExistence.DirectoryConflict ? RemoteFileExistence.Exists : fileCheck;
    }

    /// <summary>
    /// P2-08: フォルダ作成結果確認専用の厳密存在確認。
    /// 通常ファイルが存在する場合は FileConflict を返し、フォルダ作成成功と誤認しない。
    /// </summary>
    private static Task<RemoteDirectoryExistence> CheckRemoteDirectoryExistsStrictlyAsync(
        IRemoteStorageClient client,
        string remotePath,
        CancellationToken ct)
        => client.CheckDirectoryExistsStrictlyAsync(remotePath, ct);

    /// <summary>
    /// P2-03 / P2-04 (v1.2.2): FTP の存在・種類・サイズ確認用の厳密ディレクトリ一覧取得コア。
    /// ・MLST/MLSD 対応時は Auto (MLSD) を優先し、5xx 拒否時は ForceList | AllFiles -> ForceList へ安全フォールバックする。
    /// ・MLST/MLSD 非対応の旧式 FTP で LIST -a が 550 / 501 等で拒否された場合（FluentFTP 52.1.0 が 550 を空配列へ吸収する場合含む）は、
    ///   必ずフラグなしの通常 LIST (ForceList) へフォールバックし、通常一覧に見えるファイルや一時ファイルを確実に確認する。
    /// ・通常 LIST へフォールバックしたことを usedPlainListFallback=true として返し、ドットファイルの誤 NotFound 判定を防ぐ。
    /// </summary>
    internal static async Task<(FtpListItem[] Items, bool UsedPlainListFallback)> GetFtpListingForExistenceCheckCoreAsync(
        string parentDir,
        bool supportsMlst,
        Func<string, FtpListOption, CancellationToken, Task<FtpListItem[]>> strictListWithOptionAsync,
        CancellationToken ct)
    {
        static bool IsServer5xxRejection(Exception ex)
        {
            if (IsFtpProtocolRejection(ex)) return true;
            if (ex is IOException && !string.IsNullOrEmpty(ex.Message))
            {
                int paren = ex.Message.IndexOf("(5", StringComparison.Ordinal);
                if (paren >= 0 && paren + 3 < ex.Message.Length &&
                    char.IsDigit(ex.Message[paren + 2]) && char.IsDigit(ex.Message[paren + 3]))
                {
                    return true;
                }
            }
            return false;
        }

        Exception? priorMlsdEx = null;
        if (supportsMlst)
        {
            try
            {
                var mlsdItems = await strictListWithOptionAsync(parentDir, FtpListOption.Auto, ct);
                return (mlsdItems, false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception mlsdEx) when (IsServer5xxRejection(mlsdEx))
            {
                // P2-04 / P2-05 (v1.2.3): MLSD が 502 (非対応) / 501 / 550 で拒否された場合は、
                // 共通の LIST -a (空応答の通常 LIST 矛盾照合含む) -> 通常 LIST フォールバックへ合流する
                priorMlsdEx = mlsdEx;
            }
        }

        // 共通フォールバック経路 (MLSD 非対応・MLSD 5xx 拒否の双方): LIST -a -> 空応答照合 / 5xx 時は通常 LIST
        try
        {
            var allItems = await strictListWithOptionAsync(parentDir, FtpListOption.ForceList | FtpListOption.AllFiles, ct);
            if (allItems.Length > 0)
            {
                return (allItems, false);
            }

            // P2-05 (v1.2.3): MLST 通知の有無にかかわらず、LIST -a が空で成功したときは通常 LIST と照合し、
            // 通常 LIST に項目が存在すればそちらを採用して一時ファイル取り残しを防止する。
            try
            {
                var plainCheck = await strictListWithOptionAsync(parentDir, FtpListOption.ForceList, ct);
                if (plainCheck.Length > 0)
                {
                    return (plainCheck, true);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch { }

            return (allItems, false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception allEx) when (IsServer5xxRejection(allEx))
        {
            try
            {
                var plainItems = await strictListWithOptionAsync(parentDir, FtpListOption.ForceList, ct);
                return (plainItems, true);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception plainEx)
            {
                // P2-04 (v1.2.3): MLSD が 502 (機能非対応) でも後続の通常 LIST / LIST -a がパス不在コード (550/501/553) を
                // 返している場合はパス不在コードを優先送出し、親階層の一覧確認へ正しく進める。
                if (ClassifyFtpListingException(plainEx) == FtpListingResponseCategory.PermissionOrAccessDenied) throw;
                if (ClassifyFtpListingException(allEx) == FtpListingResponseCategory.PermissionOrAccessDenied) throw allEx;
                if (priorMlsdEx != null && ClassifyFtpListingException(priorMlsdEx) == FtpListingResponseCategory.PermissionOrAccessDenied) throw priorMlsdEx;
                if (IsMissingDirectoryListingCode(plainEx)) throw;
                if (IsMissingDirectoryListingCode(allEx)) throw allEx;
                if (priorMlsdEx != null && IsMissingDirectoryListingCode(priorMlsdEx)) throw priorMlsdEx;
                throw;
            }
        }
    }

    internal static async Task<(FtpListItem[] Items, bool UsedPlainListFallback)> GetFtpListingForExistenceCheckAsync(
        AsyncFtpClient client,
        string parentDir,
        bool supportsMlst,
        CancellationToken ct)
    {
        return await GetFtpListingForExistenceCheckCoreAsync(
            parentDir,
            supportsMlst,
            async (dir, opt, token) =>
            {
                client.LastReplies?.Clear();
                var items = await client.GetListing(dir, opt, token);
                ValidateFluentFtpListingClientOutcome(client, items?.Length ?? 0, throwProtocolRejectionOn5xx: true);
                return items ?? Array.Empty<FtpListItem>();
            },
            ct);
    }

    internal static bool IsMissingDirectoryListingCode(Exception ex)
        => ClassifyFtpListingException(ex) is FtpListingResponseCategory.PathNotFound or FtpListingResponseCategory.EmptyDirectory;

    /// <summary>
    /// P2-01 (v1.4.5): ディレクトリ存在確認の厳密判定コア。
    /// ・親ディレクトリ一覧が権限拒否・構文エラー・一時障害の場合は絶対に NotFound とみなさず Unknown を返す。
    /// ・親ディレクトリが不在 (PathNotFound) の場合は上位階層へ遡って親自体の不在を実一覧で確認してから NotFound を確定する。
    /// ・親ディレクトリが既存空フォルダ (EmptyDirectory かつ DirectoryExists(parentDir)==true) の場合は安全に NotFound を確定する。
    /// ・シンボリックリンク (Link) は親・対象ともに Unknown として安全停止を維持する。
    /// </summary>
    internal static async Task<RemoteDirectoryExistence> CheckRemoteDirectoryExistsStrictlyFtpCoreAsync(
        string remotePath,
        bool supportsMlst,
        Func<string, CancellationToken, Task<bool>> directoryExistsAsync,
        Func<string, CancellationToken, Task<bool>> fileExistsAsync,
        Func<string, bool, CancellationToken, Task<(FtpListItem[] Items, bool UsedPlainListFallback)>> listParentForExistenceAsync,
        CancellationToken ct)
    {
        try
        {
            if (await directoryExistsAsync(remotePath, ct))
                return RemoteDirectoryExistence.DirectoryExists;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return RemoteDirectoryExistence.Unknown; }

        try
        {
            if (await fileExistsAsync(remotePath, ct))
                return RemoteDirectoryExistence.FileConflict;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (IsMissingDirectoryListingCode(ex) || IsFtpProtocolRejection(ex))
        {
            // 未作成親フォルダ配下での FileExists プロトコル拒否は後続の一覧検証へ委ねる
        }
        catch { return RemoteDirectoryExistence.Unknown; }

        if (remotePath == "/") return RemoteDirectoryExistence.DirectoryExists;

        string currentTarget = remotePath;
        for (int depth = 0; depth < 32; depth++)
        {
            int lastSlash = currentTarget.LastIndexOf('/');
            string parentDir = lastSlash > 0 ? currentTarget[..lastSlash] : "/";
            string childName = lastSlash >= 0 ? currentTarget[(lastSlash + 1)..] : currentTarget;
            if (string.IsNullOrEmpty(childName)) return RemoteDirectoryExistence.DirectoryExists;

            try
            {
                var (listing, _) = await listParentForExistenceAsync(parentDir, supportsMlst, ct);
                var realEntries = listing.Where(x => x.Name is not ("." or "..")).ToArray();
                var exact = realEntries.FirstOrDefault(x => string.Equals(x.Name, childName, StringComparison.Ordinal));
                if (exact != null)
                {
                    if (depth == 0)
                    {
                        return exact.Type switch
                        {
                            FtpObjectType.Directory => RemoteDirectoryExistence.DirectoryExists,
                            FtpObjectType.File => RemoteDirectoryExistence.FileConflict,
                            _ => RemoteDirectoryExistence.Unknown
                        };
                    }
                    // 上位階層に親が存在するのに先ほど一覧取得に失敗した -> 矛盾・権限異常の可能性があるため安全側 Unknown
                    return RemoteDirectoryExistence.Unknown;
                }
                if (realEntries.Any(x => string.Equals(x.Name, childName, StringComparison.OrdinalIgnoreCase)))
                {
                    return RemoteDirectoryExistence.Unknown;
                }
                return RemoteDirectoryExistence.NotFound;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                var cat = ClassifyFtpListingException(ex);
                if (cat == FtpListingResponseCategory.EmptyDirectory)
                {
                    bool parentActuallyExists = false;
                    try { parentActuallyExists = await directoryExistsAsync(parentDir, ct); } catch { }
                    if (parentActuallyExists)
                    {
                        return RemoteDirectoryExistence.NotFound;
                    }
                }
                if (parentDir == "/" || cat is not (FtpListingResponseCategory.PathNotFound or FtpListingResponseCategory.EmptyDirectory))
                {
                    return RemoteDirectoryExistence.Unknown;
                }
                currentTarget = parentDir;
            }
        }
        return RemoteDirectoryExistence.Unknown;
    }

    internal static Task<RemoteDirectoryExistence> CheckRemoteDirectoryExistsStrictlyFtpAsync(
        AsyncFtpClient client,
        string remotePath,
        CancellationToken ct)
    {
        bool supportsMlstDir = false;
        try { supportsMlstDir = client.HasFeature(FtpCapability.MLST); } catch { }
        return CheckRemoteDirectoryExistsStrictlyFtpCoreAsync(
            remotePath,
            supportsMlstDir,
            directoryExistsAsync: (p, tok) => client.DirectoryExists(p, tok),
            fileExistsAsync: (p, tok) => client.FileExists(p, tok),
            listParentForExistenceAsync: (dir, mlst, tok) => GetFtpListingForExistenceCheckAsync(client, dir, mlst, tok),
            ct);
    }

    /// <summary>
    /// P1-02: リモートオブジェクト種別をファイル操作向けに厳格分類する。
    /// Directory は DirectoryConflict、Link 等の通常ファイル以外は安全側(Unknown)とし、
    /// 通常ファイル(FtpObjectType.File)のみ Exists として扱う。
    /// </summary>
    internal static RemoteFileExistence ClassifyFtpObjectTypeForFile(FtpObjectType objectType)
        => objectType switch
        {
            FtpObjectType.File => RemoteFileExistence.Exists,
            FtpObjectType.Directory => RemoteFileExistence.DirectoryConflict,
            _ => RemoteFileExistence.Unknown
        };

    internal static RemoteFileExistence ClassifyRemoteListingEntriesForFile(
        IReadOnlyList<FtpListItem> listing,
        string childName,
        int depth,
        bool isManagedInternalTempFile,
        bool supportsMlst)
    {
        var realEntries = listing.Where(x => x.Name is not ("." or "..")).ToArray();
        var exact = realEntries.FirstOrDefault(x => string.Equals(x.Name, childName, StringComparison.Ordinal));
        if (exact != null)
        {
            if (depth == 0)
            {
                return ClassifyFtpObjectTypeForFile(exact.Type);
            }
            return RemoteFileExistence.Unknown;
        }

        if (realEntries.Any(x => string.Equals(x.Name, childName, StringComparison.OrdinalIgnoreCase)))
        {
            return RemoteFileExistence.Unknown;
        }

        if (!isManagedInternalTempFile &&
            childName.StartsWith('.') &&
            !supportsMlst &&
            !realEntries.Any(x => x.Name.StartsWith('.')))
        {
            return RemoteFileExistence.Unknown;
        }

        return RemoteFileExistence.NotFound;
    }

    /// <summary>
    /// P2-04: MLST 非対応サーバーにおける存在・種類・サイズ情報の統合判定。
    /// SIZE の成功(>=0)だけで通常ファイル(Exists)と確定せず、DirectoryExists および LIST のオブジェクト種別を優先判定する。
    /// LIST で通常ファイルと確認できないユーザー対象は SIZE>=0 でも安全側(Unknown)とする。
    /// </summary>
    internal static RemoteFileExistence ResolveNonMlstFileExistence(
        RemoteFileExistence listVerdict,
        bool directoryExists,
        long sizeResult,
        bool fileExistsResult,
        bool isManagedInternalTempFile)
    {
        // P2-05: ユーザーファイル・内部管理ファイルを問わず、DirectoryExists や LIST 未確認の SIZE>=0 で通常ファイルと確定しない
        if (directoryExists)
        {
            return RemoteFileExistence.DirectoryConflict;
        }
        if (listVerdict != RemoteFileExistence.NotFound)
        {
            return listVerdict;
        }
        if (sizeResult >= 0 || fileExistsResult)
        {
            return RemoteFileExistence.Unknown;
        }
        return RemoteFileExistence.NotFound;
    }

    private static Task<RemoteFileExistence> CheckRemoteFileExistsThreeStateAsync(
        IRemoteStorageClient client,
        string remotePath,
        CancellationToken ct,
        bool isManagedInternalTempFile = false)
        => client.CheckFileExistsThreeStateAsync(remotePath, isManagedInternalTempFile, ct);

    internal static async Task<RemoteFileExistence> CheckRemoteFileExistsThreeStateFtpCoreAsync(
        string remotePath,
        bool supportsMlst,
        bool isManagedInternalTempFile,
        Func<string, CancellationToken, Task<FtpListItem?>> getObjectInfoAsync,
        Func<string, CancellationToken, Task<bool>> directoryExistsAsync,
        Func<string, CancellationToken, Task<bool>> fileExistsAsync,
        Func<string, CancellationToken, Task<long>> getFileSizeAsync,
        Func<string, bool, CancellationToken, Task<(FtpListItem[] Items, bool UsedPlainListFallback)>> listParentForExistenceAsync,
        CancellationToken ct)
    {
        // P1-02: MLST 対応サーバーでは単体照会(GetObjectInfo)を最優先実行し、ファイル／ディレクトリ／リンク種別を確実に判別
        if (supportsMlst)
        {
            try
            {
                var obj = await getObjectInfoAsync(remotePath, ct);
                if (obj != null) return ClassifyFtpObjectTypeForFile(obj.Type);
                // P2-05: MLST の GetObjectInfo が null を返した場合も即座に NotFound と断定せず後続の多段検証へ進める
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // v1.4.4: 450/5xx のプロトコル拒否や非対応時は即 Unknown 終了せず、厳格な親ディレクトリ一覧検証へフォールバックする
                if (!IsMissingDirectoryListingCode(ex) && !IsFtpProtocolRejection(ex))
                {
                    return RemoteFileExistence.Unknown;
                }
            }
        }

        // P2-04: MLST 非対応時は SIZE コマンドだけで通常ファイルと確定せず、DirectoryExists と LIST による種別確認を必ず通す
        bool directoryExists = false;
        try
        {
            directoryExists = await directoryExistsAsync(remotePath, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch { }

        if (directoryExists)
        {
            return RemoteFileExistence.DirectoryConflict;
        }

        bool fileExists = false;
        try
        {
            fileExists = await fileExistsAsync(remotePath, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // v1.4.4: 未作成フォルダ配下で FluentFTP の FileExists (NLST/SIZE) が 450/550 等のプロトコル例外を投げた場合は、
            // 即座に Unknown 終了せず後続の親ディレクトリ一覧検証へ委ねる
            if (!IsMissingDirectoryListingCode(ex) && !IsFtpProtocolRejection(ex))
            {
                return RemoteFileExistence.Unknown;
            }
            fileExists = false;
        }

        long sz = -1;
        try
        {
            sz = await getFileSizeAsync(remotePath, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch { }

        // 親ディレクトリ一覧(LIST/MLSD)でファイル種別・不存在を厳格検証
        string currentTarget = remotePath;
        bool depth0HadEmptyList450 = false;
        bool retriedAfterConcurrentDirCreation = false;

        for (int depth = 0; depth < 32; depth++)
        {
            int lastSlash = currentTarget.LastIndexOf('/');
            string parentDir = lastSlash > 0 ? currentTarget[..lastSlash] : "/";
            string childName = lastSlash >= 0 ? currentTarget[(lastSlash + 1)..] : currentTarget;
            if (string.IsNullOrEmpty(childName)) return RemoteFileExistence.Unknown;

            try
            {
                var (listing, usedPlainListFallback) = await listParentForExistenceAsync(parentDir, supportsMlst, ct);
                bool effectiveHasDotVisibility = supportsMlst && !usedPlainListFallback;
                var listVerdict = ClassifyRemoteListingEntriesForFile(listing, childName, depth, isManagedInternalTempFile, effectiveHasDotVisibility);
                if (depth == 0)
                {
                    return ResolveNonMlstFileExistence(listVerdict, directoryExists, sz, fileExists, isManagedInternalTempFile);
                }

                if (listVerdict == RemoteFileExistence.NotFound)
                {
                    return RemoteFileExistence.NotFound;
                }

                // v1.4.4: 上位階層の一覧に対象の親フォルダが「通常ディレクトリ (Directory)」として存在している場合:
                // 1) ProFTPD 等が既存空フォルダに対して "450 No files found" を返していたケース（かつ FileExists/Size も不存在）は安全に NotFound と確定。
                // 2) 並列ワーカーが直前に新規フォルダを作成した直後の競合ケースは、depth=0 を 1 回だけ再確認してファイル有無を確定する。
                // ※ シンボリックリンク (Link) や同名通常ファイル (File) の場合は安全側 (Unknown) を維持。
                var exactParentEntry = listing
                    .Where(x => x.Name is not ("." or ".."))
                    .FirstOrDefault(x => string.Equals(x.Name, childName, StringComparison.Ordinal));
                if (exactParentEntry is { Type: FtpObjectType.Directory })
                {
                    if (depth == 1 && depth0HadEmptyList450 && !directoryExists && !fileExists && sz < 0)
                    {
                        bool isHiddenDotFile = !isManagedInternalTempFile && childName.StartsWith('.');
                        int targetSlash = remotePath.LastIndexOf('/');
                        string targetLeaf = targetSlash >= 0 ? remotePath[(targetSlash + 1)..] : remotePath;
                        bool targetIsHiddenDot = !isManagedInternalTempFile && targetLeaf.StartsWith('.') && !effectiveHasDotVisibility;
                        if (!isHiddenDotFile && !targetIsHiddenDot)
                        {
                            return RemoteFileExistence.NotFound;
                        }
                    }

                    if (!retriedAfterConcurrentDirCreation)
                    {
                        retriedAfterConcurrentDirCreation = true;
                        currentTarget = remotePath;
                        depth = -1; // 次ループで depth = 0 を再検証
                        continue;
                    }
                }

                return listVerdict;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // P2-03 (v1.2.2) / v1.4.4: 未作成フォルダや空フォルダへの MLSD/LIST で 501 / 550 / 553 または明確な 450 不在・空応答が返った場合は
                // 即座に NotFound とは決めつけず、参照可能な上位階層の一覧から対象フォルダの不在・種別を確認する。
                if (depth == 0 && IsUnambiguousEmptyList450Exception(ex))
                {
                    depth0HadEmptyList450 = true;
                }
                if (parentDir == "/" || !IsMissingDirectoryListingCode(ex))
                {
                    // ルート直下 ("/") で明確な空ディレクトリ応答 (450 No files found) のみ NotFound を許容
                    if (parentDir == "/" && depth == 0 && IsUnambiguousEmptyList450Exception(ex) && !directoryExists && !fileExists && sz < 0)
                    {
                        return RemoteFileExistence.NotFound;
                    }
                    return RemoteFileExistence.Unknown;
                }
                currentTarget = parentDir;
            }
        }

        return RemoteFileExistence.Unknown;
    }

    internal static Task<RemoteFileExistence> CheckRemoteFileExistsThreeStateFtpAsync(
        AsyncFtpClient client,
        string remotePath,
        CancellationToken ct,
        bool isManagedInternalTempFile = false)
    {
        bool supportsMlst = false;
        try { supportsMlst = client.HasFeature(FtpCapability.MLST); } catch { }
        return CheckRemoteFileExistsThreeStateFtpCoreAsync(
            remotePath,
            supportsMlst,
            isManagedInternalTempFile,
            getObjectInfoAsync: (p, tok) => client.GetObjectInfo(p, dateModified: false, tok),
            directoryExistsAsync: (p, tok) => client.DirectoryExists(p, tok),
            fileExistsAsync: (p, tok) => client.FileExists(p, tok),
            getFileSizeAsync: (p, tok) => client.GetFileSize(p, -1, tok),
            listParentForExistenceAsync: (dir, mlst, tok) => GetFtpListingForExistenceCheckAsync(client, dir, mlst, tok),
            ct);
    }

    /// <summary>
    /// P1-02: リモート対象が通常ファイルであることを確認した上でサイズを取得する。
    /// 戻り値: >=0 通常ファイルかつサイズ確認済み / -1 通常ファイル確認済みだがサイズ取得不能 / -2 通常ファイル確認失敗(ディレクトリ・リンク・不存在・不明)
    /// </summary>
    private static async Task<long> TryGetVerifiedRemoteFileSizeAsync(
        IRemoteStorageClient client,
        string remotePath,
        CancellationToken ct)
    {
        int lastSlash = remotePath.LastIndexOf('/');
        string remoteDir = lastSlash > 0 ? remotePath[..lastSlash] : "/";
        return await VerifyRemoteFileKindAndSizeAsync(client, remoteDir, remotePath, isManagedInternalTempFile: false, ct);
    }

    internal static string ComputeFileSha256Strict(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// P1-04 / P2-08: manifest.json を排他ロック下で確実に保存する（失敗時は例外を握りつぶさず伝播）。
    /// </summary>
    internal static void WriteBackupManifestStrict(
        string snapshotDir,
        FtpConnectionInfo connInfo,
        string siteLabel,
        string remoteBaseDir,
        ConcurrentDictionary<string, BackupFileSnapshot> snapshots,
        object syncRoot,
        BackupFileSnapshot? pendingCommitEntry = null)
    {
        if (string.IsNullOrWhiteSpace(snapshotDir))
        {
            throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, "バックアップスナップショットディレクトリが未確定です。");
        }

        lock (syncRoot)
        {
            // P1-05: マニフェストの永続保存に成功した後にのみメモリ上のスナップショット辞書を確定する
            var mergedMap = new Dictionary<string, BackupFileSnapshot>(snapshots, StringComparer.Ordinal);
            if (pendingCommitEntry != null)
            {
                mergedMap[pendingCommitEntry.RemotePath] = pendingCommitEntry;
            }

            var backedEntries = mergedMap.Values
                .Where(s => s.RemoteExisted && !string.IsNullOrWhiteSpace(s.BackupLocalPath))
                .OrderBy(s => s.RemotePath, StringComparer.Ordinal)
                .ToList();
            if (backedEntries.Count == 0) return;

            string manifestPath = Path.Combine(snapshotDir, "manifest.json");

            static JsonObject BuildManifestEntryJsonObject(BackupFileSnapshot e) => new()
            {
                ["remotePath"] = e.RemotePath,
                ["relativeBackupPath"] = e.RelativeBackupPath,
                ["originalSize"] = e.RemoteSize,
                ["remoteModifiedUtc"] = e.RemoteModifiedUtc > DateTime.MinValue ? e.RemoteModifiedUtc.ToString("O") : "",
                ["sha256"] = e.Sha256,
                ["renamedForWindows"] = e.RenamedForWindows,
                ["wasRebackedUpBeforeUpload"] = e.WasRebackedUpBeforeUpload
            };

            bool IsDiskEntryIntactOnDisk(JsonObject diskObj)
            {
                string? rel = diskObj["relativeBackupPath"] is JsonValue rv && rv.TryGetValue(out string? rs) ? rs : null;
                string? sha = diskObj["sha256"] is JsonValue sv && sv.TryGetValue(out string? ss) ? ss : null;
                if (string.IsNullOrWhiteSpace(rel) || string.IsNullOrWhiteSpace(sha)) return false;
                long sz = diskObj["originalSize"] is JsonValue szv && szv.TryGetValue(out long lsz) ? lsz : -1L;
                string fullPath = Path.GetFullPath(Path.Combine(snapshotDir, rel.Replace('/', Path.DirectorySeparatorChar)));
                if (!IsPathUnderDirectory(fullPath, Path.GetFullPath(snapshotDir))) return false;
                var probeSnap = new BackupFileSnapshot(
                    RemotePath: diskObj["remotePath"]?.GetValue<string>() ?? "",
                    RemoteExisted: true,
                    RemoteSize: sz,
                    RemoteModifiedUtc: DateTime.MinValue,
                    BackupLocalPath: fullPath,
                    RelativeBackupPath: rel,
                    Sha256: sha,
                    RenamedForWindows: false);
                return IsExistingLocalBackupFileIntact(probeSnap);
            }

            static bool IsDiskEntryAutoRecovered(JsonObject diskObj)
                => diskObj["recoveredByAutoRecovery"] is JsonValue bv && bv.TryGetValue(out bool b) && b;

            List<BackupFileSnapshot>? persistedMergedSnapshots = null;
            try
            {
                // P2-01 (v1.2.12) / P2-02 (v1.2.13): 通常アップロード側も自動復旧側と同一の MutateBackupManifestLockedStrict へ統一し、
                // ロック内でディスク上の最新 manifest.json を読み込み、他プロセス・自動復旧の更新内容を絶対に失わずに統合保存・再検証したうえで、
                // 統合済みの最新スナップショット情報をメモリ上の snapshots 辞書へも一貫反映する。
                MutateBackupManifestLockedStrict(
                    snapshotDir,
                    manifestPath,
                    connInfo,
                    siteLabel,
                    remoteBaseDir,
                    mutateManifest: (rootObj, entriesArr, _nowUtc) =>
                    {
                        var diskByRemote = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
                        foreach (var node in entriesArr)
                        {
                            if (node is JsonObject obj)
                            {
                                string rp = obj["remotePath"]?.GetValue<string>() ?? "";
                                if (!string.IsNullOrWhiteSpace(rp))
                                {
                                    diskByRemote[rp] = (JsonObject)obj.DeepClone();
                                }
                            }
                        }

                        if (pendingCommitEntry != null)
                        {
                            // 今回のコミット対象は最新スナップショットで確実に上書きする
                            diskByRemote[pendingCommitEntry.RemotePath] = BuildManifestEntryJsonObject(pendingCommitEntry);
                        }

                        foreach (var e in backedEntries)
                        {
                            if (pendingCommitEntry != null && string.Equals(e.RemotePath, pendingCommitEntry.RemotePath, StringComparison.Ordinal))
                            {
                                continue;
                            }

                            if (!diskByRemote.TryGetValue(e.RemotePath, out var existingDisk))
                            {
                                diskByRemote[e.RemotePath] = BuildManifestEntryJsonObject(e);
                                continue;
                            }

                            // 自動復旧または他プロセスによって最新かつ健全な実ファイルへ更新済みのエントリは、
                            // メモリ上の古い snapshots で上書き巻き戻ししない
                            if (IsDiskEntryAutoRecovered(existingDisk) && IsDiskEntryIntactOnDisk(existingDisk))
                            {
                                continue;
                            }

                            if (pendingCommitEntry != null)
                            {
                                // 個別ファイル再退避時は、他ファイルのディスク側が既に健全な別パスへ更新されていればそれを尊重する
                                string diskRel = existingDisk["relativeBackupPath"]?.GetValue<string>() ?? "";
                                if (!string.Equals(diskRel, e.RelativeBackupPath, StringComparison.Ordinal) &&
                                    IsDiskEntryIntactOnDisk(existingDisk))
                                {
                                    continue;
                                }
                            }

                            diskByRemote[e.RemotePath] = BuildManifestEntryJsonObject(e);
                        }

                        var sortedArr = new JsonArray();
                        var mergedForMemory = new List<BackupFileSnapshot>(diskByRemote.Count);
                        foreach (var kv in diskByRemote.OrderBy(k => k.Key, StringComparer.Ordinal))
                        {
                            sortedArr.Add(kv.Value);
                            if (TryParseBackupSnapshotFromManifestEntry(snapshotDir, kv.Value, out var parsedSnap, out bool _))
                            {
                                mergedForMemory.Add(parsedSnap);
                            }
                        }
                        rootObj["entries"] = sortedArr;
                        persistedMergedSnapshots = mergedForMemory;
                    },
                    verifyPersistedEntries: verifyArr =>
                    {
                        if (pendingCommitEntry != null)
                        {
                            return verifyArr.Any(n =>
                                n is JsonObject o &&
                                string.Equals(o["remotePath"]?.GetValue<string>(), pendingCommitEntry.RemotePath, StringComparison.Ordinal) &&
                                string.Equals(o["relativeBackupPath"]?.GetValue<string>(), pendingCommitEntry.RelativeBackupPath, StringComparison.Ordinal) &&
                                string.Equals(o["sha256"]?.GetValue<string>(), pendingCommitEntry.Sha256, StringComparison.OrdinalIgnoreCase));
                        }
                        var verifiedRemotes = new HashSet<string>(
                            verifyArr.OfType<JsonObject>().Select(o => o["remotePath"]?.GetValue<string>() ?? ""),
                            StringComparer.Ordinal);
                        return backedEntries.All(e => verifiedRemotes.Contains(e.RemotePath));
                    });

                // P2-02 (v1.2.13): ディスクへ確定保存・再検証された最新の統合エントリ群をメモリ上の snapshots へ同期反映する
                if (persistedMergedSnapshots != null)
                {
                    foreach (var synced in persistedMergedSnapshots)
                    {
                        snapshots[synced.RemotePath] = synced;
                    }
                }
                if (pendingCommitEntry != null)
                {
                    snapshots[pendingCommitEntry.RemotePath] = pendingCommitEntry;
                }
            }
            catch (NonRetryableTransferException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"バックアップ復元マニフェスト(manifest.json)の保存に失敗しました: {ex.Message}",
                    ex);
            }
        }
    }

    /// <summary>
    /// P2-02 (v1.2.13): manifest.json の 1 エントリ (JsonObject) からメモリ管理用の BackupFileSnapshot を安全に復元する。
    /// スナップショットディレクトリ外を指す相対パス (パストラバーサル) や必須項目欠落は拒否する。
    /// </summary>
    internal static bool TryParseBackupSnapshotFromManifestEntry(
        string snapshotDir,
        JsonObject? entryObj,
        out BackupFileSnapshot snapshot,
        out bool recoveredByAutoRecovery)
    {
        snapshot = null!;
        recoveredByAutoRecovery = false;
        if (entryObj == null || string.IsNullOrWhiteSpace(snapshotDir)) return false;

        string? remotePath = entryObj["remotePath"] is JsonValue rpv && rpv.TryGetValue(out string? rps) ? rps : null;
        string? relPath = entryObj["relativeBackupPath"] is JsonValue relv && relv.TryGetValue(out string? rels) ? rels : null;
        string? sha = entryObj["sha256"] is JsonValue shav && shav.TryGetValue(out string? shas) ? shas : null;
        if (string.IsNullOrWhiteSpace(remotePath) || string.IsNullOrWhiteSpace(relPath) || string.IsNullOrWhiteSpace(sha))
        {
            return false;
        }

        string fullSnapDir = Path.GetFullPath(snapshotDir);
        string fullLocalPath;
        try
        {
            fullLocalPath = Path.GetFullPath(Path.Combine(fullSnapDir, relPath.Replace('/', Path.DirectorySeparatorChar)));
        }
        catch
        {
            return false;
        }
        if (!IsPathUnderDirectory(fullLocalPath, fullSnapDir))
        {
            return false;
        }

        long origSize = entryObj["originalSize"] is JsonValue szv && szv.TryGetValue(out long lsz) ? lsz : -1L;
        DateTime modUtc = DateTime.MinValue;
        if (entryObj["remoteModifiedUtc"] is JsonValue mv && mv.TryGetValue(out string? ms) && !string.IsNullOrWhiteSpace(ms))
        {
            if (DateTime.TryParse(ms, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                out var parsedDt))
            {
                modUtc = parsedDt;
            }
        }
        static bool ReadJsonBool(JsonObject obj, string propName)
        {
            if (obj[propName] is JsonValue jv && jv.TryGetValue(out bool bv)) return bv;
            return false;
        }
        bool renamedWin = ReadJsonBool(entryObj, "renamedForWindows");
        bool wasRebacked = ReadJsonBool(entryObj, "wasRebackedUpBeforeUpload");
        recoveredByAutoRecovery = ReadJsonBool(entryObj, "recoveredByAutoRecovery");

        snapshot = new BackupFileSnapshot(
            RemotePath: remotePath,
            RemoteExisted: true,
            RemoteSize: origSize,
            RemoteModifiedUtc: modUtc,
            BackupLocalPath: fullLocalPath,
            RelativeBackupPath: relPath.Replace('\\', '/'),
            Sha256: sha,
            RenamedForWindows: renamedWin,
            WasRebackedUpBeforeUpload: wasRebacked || recoveredByAutoRecovery);
        return true;
    }

    internal enum ManifestShortReadStatus
    {
        Found = 0,
        NotFound = 1,
        LockFailed = 2,
        ReadFailed = 3
    }

    /// <summary>
    /// P2-01 / P2-02 (v1.2.15): 最小ロック時間で manifest.json を読み込み、
    /// 「存在 (Found)」「不存在 (NotFound)」「ロック取得失敗 (LockFailed)」「読込失敗 (ReadFailed)」を厳密区別して返す。
    /// ロック待機中も CancellationToken を伝播し、キャンセル時は OperationCanceledException を送出する。
    /// </summary>
    internal static (ManifestShortReadStatus Status, string RawSha256, byte[]? RawBytes, string? ErrorDetail) TryReadManifestRawUnderShortLock(
        string snapshotDir,
        string manifestPath,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(snapshotDir) || string.IsNullOrWhiteSpace(manifestPath))
        {
            return (ManifestShortReadStatus.NotFound, "", null, null);
        }
        if (!Directory.Exists(snapshotDir))
        {
            return (ManifestShortReadStatus.NotFound, "", null, null);
        }

        try
        {
            // P2-01 (v1.2.14) / P2-02 (v1.2.15): 排他ロック保持は manifest.json のバイト読込のみ (<1ms) かつキャンセル対応
            byte[]? rawBytes = ExecuteWithBackupManifestLock(
                snapshotDir,
                () => File.Exists(manifestPath) ? File.ReadAllBytes(manifestPath) : null,
                ct: ct);
            ct.ThrowIfCancellationRequested();
            if (rawBytes == null)
            {
                return (ManifestShortReadStatus.NotFound, "", null, null);
            }
            string rawSha = Convert.ToHexString(SHA256.HashData(rawBytes)).ToLowerInvariant();
            return (ManifestShortReadStatus.Found, rawSha, rawBytes, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException tex)
        {
            return (ManifestShortReadStatus.LockFailed, "", null, tex.Message);
        }
        catch (Exception ex)
        {
            return (ManifestShortReadStatus.ReadFailed, "", null, ex.Message);
        }
    }

    private static (bool ParseSucceeded, List<(BackupFileSnapshot Snap, bool WasAutoRecovered)> Entries, string? ErrorDetail) ParseManifestEntriesUnlocked(
        string snapshotDir,
        byte[]? rawBytes)
    {
        var result = new List<(BackupFileSnapshot Snap, bool WasAutoRecovered)>();
        if (rawBytes == null || rawBytes.Length == 0)
        {
            return (false, result, "manifest.json が空です。");
        }
        try
        {
            string rawJson = Encoding.UTF8.GetString(rawBytes);
            if (JsonNode.Parse(rawJson) is not JsonObject rootObj || rootObj["entries"] is not JsonArray entriesArr)
            {
                return (false, result, "manifest.json に有効な entries 配列が存在しません。");
            }
            int corruptEntryCount = 0;
            foreach (var node in entriesArr)
            {
                if (node is not JsonObject entryObj)
                {
                    corruptEntryCount++;
                    continue;
                }
                if (TryParseBackupSnapshotFromManifestEntry(snapshotDir, entryObj, out var diskSnap, out bool wasAutoRecovered))
                {
                    result.Add((diskSnap, wasAutoRecovered));
                }
                else
                {
                    corruptEntryCount++;
                }
            }
            if (corruptEntryCount > 0)
            {
                return (false, result, $"manifest.json 内に解析不能・破損エントリが {corruptEntryCount:N0} 件含まれています。");
            }
            return (true, result, null);
        }
        catch (Exception ex)
        {
            return (false, result, ex.Message);
        }
    }

    /// <summary>
    /// P2-02 (v1.2.15): すでに完了したアップロード結果 (uploadRes.WasCanceled) と、
    /// アップロード完了後に実行されたバックアップ最終検証の中断・保留状態 (reconciledSummary.ReconciliationStatus) を
    /// 混同せず明確に分離して TransferResult へ反映する。
    /// </summary>
    internal static TransferResult ApplyPostUploadBackupReconciliationResult(
        TransferResult uploadResult,
        UploadBackupSummary? reconciledSummary)
    {
        return uploadResult with { BackupSummary = reconciledSummary };
    }

    /// <summary>
    /// P1-01 (v1.2.3) / P2-02 (v1.2.13) / P2-01 (v1.2.14) / P2-01,P2-02 (v1.2.15):
    /// 転送終了時点でディスク上の最新 manifest.json とメモリ上の Snapshots を同期し、
    /// 実際に健全に存在するローカル退避ファイル数・容量・ManifestPath・終了状態 (ReconciliationStatus) を一貫集計する非同期版。
    /// ・Task.Run により GUI スレッドから完全分離して実行し、大容量バックアップ検証中の画面フリーズを防止する。
    /// ・同一ファイルに対する SHA-256 計算を 1 パス内メモ化キャッシュにより最大 1 回へ削減する。
    /// ・排他ロック待機を含め全段階で CancellationToken を監視し、最終確定直前にもキャンセル状態を再確認する。
    /// ・終了状態を Verified / DeferredConcurrentUpdate / ManifestReadFailed / LockFailed / Canceled / Incomplete で厳密区別する。
    /// </summary>
    internal static Task<UploadBackupSummary?> ReconcileBackupSummaryWithLiveFilesAsync(
        UploadBackupSummary? summary,
        CancellationToken ct = default,
        Action<int, int, int, string>? onBackupProgress = null,
        Action<string>? log = null,
        Func<string, CancellationToken, string>? computeSha256Override = null,
        Action<int>? onBeforePostPassManifestCheckForTest = null)
    {
        if (summary == null || !summary.Enabled || summary.Snapshots == null)
        {
            return Task.FromResult(summary);
        }

        return Task.Run<UploadBackupSummary?>(() =>
            ReconcileBackupSummaryWithLiveFilesCore(summary, ct, onBackupProgress, log, computeSha256Override, onBeforePostPassManifestCheckForTest),
            CancellationToken.None);
    }

    /// <summary>
    /// 既存単体テスト互換の同期ラッパー（内部は単一パス SHA-256 最適化＋厳密終了状態判定を共有）。
    /// </summary>
    internal static UploadBackupSummary? ReconcileBackupSummaryWithLiveFiles(UploadBackupSummary? summary)
    {
        if (summary == null || !summary.Enabled || summary.Snapshots == null) return summary;
        return ReconcileBackupSummaryWithLiveFilesCore(summary, CancellationToken.None, null, null, null, null);
    }

    private static UploadBackupSummary ReconcileBackupSummaryWithLiveFilesCore(
        UploadBackupSummary summary,
        CancellationToken ct,
        Action<int, int, int, string>? onBackupProgress,
        Action<string>? log,
        Func<string, CancellationToken, string>? computeSha256Override,
        Action<int>? onBeforePostPassManifestCheckForTest)
    {
        var snapshots = summary.Snapshots!;
        string snapshotDir = summary.SnapshotDirectory ?? "";
        string manifestPath = !string.IsNullOrWhiteSpace(summary.ManifestPath)
            ? summary.ManifestPath
            : (!string.IsNullOrWhiteSpace(snapshotDir) ? Path.Combine(snapshotDir, "manifest.json") : "");

        // 同一物理ファイル (正規化パス, バイト長, UTC 更新時刻ティック) -> 算出済み SHA-256 のメモ化キャッシュ
        var fileHashCache = new Dictionary<(string KeyPath, long Length, long LastWriteUtcTicks), string>();

        bool VerifySnapshotIntactMemoized(BackupFileSnapshot snap, CancellationToken token)
        {
            if (!snap.RemoteExisted) return true;
            if (string.IsNullOrWhiteSpace(snap.BackupLocalPath) || string.IsNullOrWhiteSpace(snap.Sha256))
            {
                return false;
            }
            token.ThrowIfCancellationRequested();

            try
            {
                string fullPath = Path.GetFullPath(snap.BackupLocalPath);
                var fi = new FileInfo(fullPath);
                if (!fi.Exists) return false;
                if (snap.RemoteSize >= 0 && fi.Length != snap.RemoteSize) return false;

                string keyPath = OperatingSystem.IsWindows() ? fullPath.ToLowerInvariant() : fullPath;
                long lenBefore = fi.Length;
                long mtimeBefore = fi.LastWriteTimeUtc.Ticks;

                if (fileHashCache.TryGetValue((keyPath, lenBefore, mtimeBefore), out string? cachedSha))
                {
                    return string.Equals(cachedSha, snap.Sha256.Trim(), StringComparison.OrdinalIgnoreCase);
                }

                string actualSha;
                long actualLen;
                long actualMtime;
                if (computeSha256Override != null)
                {
                    actualSha = computeSha256Override(fullPath, token);
                    fi.Refresh();
                    if (!fi.Exists) return false;
                    actualLen = fi.Length;
                    actualMtime = fi.LastWriteTimeUtc.Ticks;
                    if (snap.RemoteSize >= 0 && actualLen != snap.RemoteSize) return false;
                }
                else
                {
                    using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    actualLen = fs.Length;
                    if (snap.RemoteSize >= 0 && actualLen != snap.RemoteSize) return false;
                    actualSha = ComputeFileSha256Cancellable(fs, token);
                    actualMtime = File.GetLastWriteTimeUtc(fullPath).Ticks;
                }

                fileHashCache[(keyPath, actualLen, actualMtime)] = actualSha;
                if (actualLen == lenBefore && actualMtime == mtimeBefore)
                {
                    fileHashCache[(keyPath, lenBefore, mtimeBefore)] = actualSha;
                }
                return string.Equals(actualSha, snap.Sha256.Trim(), StringComparison.OrdinalIgnoreCase);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return false;
            }
        }

        Dictionary<string, BackupFileSnapshot> CopyMemorySnapshotsBrief()
        {
            if (summary.ManifestSyncRoot != null)
            {
                lock (summary.ManifestSyncRoot)
                {
                    return new Dictionary<string, BackupFileSnapshot>(snapshots, StringComparer.Ordinal);
                }
            }
            return new Dictionary<string, BackupFileSnapshot>(snapshots, StringComparer.Ordinal);
        }

        void CommitAdoptedSnapshotsBrief(Dictionary<string, BackupFileSnapshot> adoptedUpdates)
        {
            if (adoptedUpdates.Count == 0) return;
            if (summary.ManifestSyncRoot != null)
            {
                lock (summary.ManifestSyncRoot)
                {
                    foreach (var kv in adoptedUpdates)
                    {
                        snapshots[kv.Key] = kv.Value;
                    }
                }
            }
            else
            {
                foreach (var kv in adoptedUpdates)
                {
                    snapshots[kv.Key] = kv.Value;
                }
            }
        }

        int verifiedIntactCount = 0;
        int verifiedCorruptedCount = 0;
        int verifiedMissingManifestEntries = 0;
        int verifiedMismatchedManifestEntries = 0;
        long verifiedIntactBytes = 0;
        int newFileCount = 0;
        bool manifestFileExists = false;
        BackupReconciliationStatus finalStatus = BackupReconciliationStatus.Incomplete;
        string? finalNote = null;

        try
        {
            ct.ThrowIfCancellationRequested();

            var (readStatus, manifestSha, manifestRawBytes, readErr) = TryReadManifestRawUnderShortLock(snapshotDir, manifestPath, ct);
            ct.ThrowIfCancellationRequested();
            manifestFileExists = readStatus == ManifestShortReadStatus.Found;

            bool initialManifestReadDegraded = false;
            if (readStatus == ManifestShortReadStatus.LockFailed)
            {
                initialManifestReadDegraded = true;
                finalStatus = BackupReconciliationStatus.LockFailed;
                finalNote = $"manifest.json の排他ロック取得に失敗したため最新ディスク情報との照合を完了できませんでした ({readErr})。";
                log?.Invoke($"[バックアップ最終検証・ロック失敗] {finalNote}");
            }
            else if (readStatus == ManifestShortReadStatus.ReadFailed)
            {
                initialManifestReadDegraded = true;
                finalStatus = BackupReconciliationStatus.ManifestReadFailed;
                finalNote = $"manifest.json の読み込みに失敗したため最新ディスク情報との照合を完了できませんでした ({readErr})。";
                log?.Invoke($"[バックアップ最終検証・読込失敗] {finalNote}");
            }

            const int maxReconcilePasses = 3; // 初回 1 回 ＋ 並行更新検知時の再検証最大 2 回
            for (int pass = 0; pass < maxReconcilePasses; pass++)
            {
                ct.ThrowIfCancellationRequested();

                bool manifestParseFailedThisPass = false;
                string? manifestParseErr = null;
                List<(BackupFileSnapshot Snap, bool WasAutoRecovered)> diskEntries;
                if (readStatus == ManifestShortReadStatus.Found)
                {
                    var (parseOk, parsedEntries, parseErr) = ParseManifestEntriesUnlocked(snapshotDir, manifestRawBytes);
                    diskEntries = parsedEntries;
                    if (!parseOk)
                    {
                        manifestParseFailedThisPass = true;
                        manifestParseErr = parseErr;
                    }
                }
                else
                {
                    diskEntries = new List<(BackupFileSnapshot Snap, bool WasAutoRecovered)>();
                }

                var memCopy = CopyMemorySnapshotsBrief();
                var diskByRemote = new Dictionary<string, (BackupFileSnapshot Snap, bool WasAutoRecovered)>(StringComparer.Ordinal);
                foreach (var d in diskEntries)
                {
                    diskByRemote[d.Snap.RemotePath] = d;
                }

                var allRemotePaths = new HashSet<string>(memCopy.Keys, StringComparer.Ordinal);
                foreach (var rp in diskByRemote.Keys) allRemotePaths.Add(rp);

                var orderedRemotes = allRemotePaths.OrderBy(p => p, StringComparer.Ordinal).ToList();
                int totalCandidates = orderedRemotes.Count(rp =>
                    (diskByRemote.ContainsKey(rp)) ||
                    (memCopy.TryGetValue(rp, out var ms) && ms.RemoteExisted));

                var adoptedUpdates = new Dictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);
                int passChecked = 0;
                int passIntact = 0;
                int passCorrupted = 0;
                int passMissingManifestEntries = 0;
                int passMismatchedManifestEntries = 0;
                long passBytes = 0;
                int passNew = 0;

                foreach (string remotePath in orderedRemotes)
                {
                    ct.ThrowIfCancellationRequested();

                    bool hasDisk = diskByRemote.TryGetValue(remotePath, out var diskItem);
                    bool hasMem = memCopy.TryGetValue(remotePath, out var memSnap);

                    if (!hasDisk && hasMem && !memSnap!.RemoteExisted)
                    {
                        passNew++;
                        continue;
                    }

                    BackupFileSnapshot? winner = null;
                    bool winnerIntact = false;

                    if (hasDisk)
                    {
                        bool preferDisk =
                            !hasMem ||
                            !memSnap!.RemoteExisted ||
                            diskItem.WasAutoRecovered ||
                            !string.Equals(memSnap.RelativeBackupPath, diskItem.Snap.RelativeBackupPath, StringComparison.Ordinal);

                        if (preferDisk)
                        {
                            if (VerifySnapshotIntactMemoized(diskItem.Snap, ct))
                            {
                                winner = diskItem.Snap;
                                winnerIntact = true;
                                adoptedUpdates[remotePath] = diskItem.Snap;
                            }
                            else if (hasMem && memSnap!.RemoteExisted && VerifySnapshotIntactMemoized(memSnap, ct))
                            {
                                passMismatchedManifestEntries++;
                                winner = memSnap;
                                winnerIntact = true;
                            }
                            else
                            {
                                winner = hasMem ? memSnap : diskItem.Snap;
                                winnerIntact = false;
                            }
                        }
                        else
                        {
                            // メモリ側とディスク側が同一相対パスを指している: 1 回の SHA-256 計算で両方を確定
                            if (VerifySnapshotIntactMemoized(diskItem.Snap, ct))
                            {
                                winner = diskItem.Snap;
                                winnerIntact = true;
                                if (!string.Equals(memSnap!.Sha256, diskItem.Snap.Sha256, StringComparison.OrdinalIgnoreCase))
                                {
                                    adoptedUpdates[remotePath] = diskItem.Snap;
                                }
                            }
                            else if (!string.Equals(memSnap!.Sha256, diskItem.Snap.Sha256, StringComparison.OrdinalIgnoreCase) &&
                                     VerifySnapshotIntactMemoized(memSnap, ct))
                            {
                                passMismatchedManifestEntries++;
                                winner = memSnap;
                                winnerIntact = true;
                            }
                            else
                            {
                                winner = memSnap;
                                winnerIntact = false;
                            }
                        }
                    }
                    else if (hasMem && memSnap!.RemoteExisted)
                    {
                        // P2-01 (v1.3.3): 実ファイルの健全性検証と、ディスク上 manifest.json のエントリ完全性を分離して検証する
                        if (manifestFileExists)
                        {
                            passMissingManifestEntries++;
                        }
                        winner = memSnap;
                        winnerIntact = VerifySnapshotIntactMemoized(memSnap, ct);
                    }

                    passChecked++;
                    if (winnerIntact && winner != null)
                    {
                        passIntact++;
                        passBytes += Math.Max(0, winner.RemoteSize);
                    }
                    else
                    {
                        passCorrupted++;
                    }

                    verifiedIntactCount = passIntact;
                    verifiedCorruptedCount = passCorrupted;
                    verifiedMissingManifestEntries = passMissingManifestEntries;
                    verifiedMismatchedManifestEntries = passMismatchedManifestEntries;
                    verifiedIntactBytes = passBytes;
                    newFileCount = passNew;
                    onBackupProgress?.Invoke(passChecked, passIntact, Math.Max(1, totalCandidates), remotePath);
                }

                // P2-01 (v1.2.15) / P2-03 (v1.3.2): 初期読込でロック失敗・読込失敗・JSON 部分破損があった場合は正常完了 (Verified) にしない
                if (initialManifestReadDegraded)
                {
                    ct.ThrowIfCancellationRequested();
                    verifiedIntactCount = passIntact;
                    verifiedCorruptedCount = passCorrupted;
                    verifiedMissingManifestEntries = passMissingManifestEntries;
                    verifiedMismatchedManifestEntries = passMismatchedManifestEntries;
                    verifiedIntactBytes = passBytes;
                    newFileCount = passNew;
                    break;
                }
                if (manifestParseFailedThisPass)
                {
                    ct.ThrowIfCancellationRequested();
                    finalStatus = BackupReconciliationStatus.ManifestReadFailed;
                    finalNote = $"manifest.json の解析に失敗または部分破損を検出したため最新ディスク情報との整合を確定できませんでした ({manifestParseErr})。";
                    log?.Invoke($"[バックアップ最終検証・解析失敗] {finalNote}");
                    verifiedIntactCount = passIntact;
                    verifiedCorruptedCount = passCorrupted;
                    verifiedMissingManifestEntries = passMissingManifestEntries;
                    verifiedMismatchedManifestEntries = passMismatchedManifestEntries;
                    verifiedIntactBytes = passBytes;
                    newFileCount = passNew;
                    break;
                }

                // テストフック（並行更新や最終確定直前キャンセルの決定的検証用）
                onBeforePostPassManifestCheckForTest?.Invoke(pass);
                ct.ThrowIfCancellationRequested();

                // 検証中に別プロセス（自動復旧等）が manifest.json を並行更新していないかを最小ロックで再確認
                if (!string.IsNullOrWhiteSpace(snapshotDir) && !string.IsNullOrWhiteSpace(manifestPath))
                {
                    var (reStatus, reSha, reRawBytes, reErr) = TryReadManifestRawUnderShortLock(snapshotDir, manifestPath, ct);
                    ct.ThrowIfCancellationRequested();

                    if (reStatus == ManifestShortReadStatus.LockFailed)
                    {
                        finalStatus = BackupReconciliationStatus.LockFailed;
                        finalNote = $"最終確認時の manifest.json 排他ロック取得に失敗したため検証結果を確定できませんでした ({reErr})。";
                        log?.Invoke($"[バックアップ最終検証・最終確認ロック失敗] {finalNote}");
                        verifiedIntactCount = passIntact;
                        verifiedIntactBytes = passBytes;
                        newFileCount = passNew;
                        break;
                    }
                    if (reStatus == ManifestShortReadStatus.ReadFailed)
                    {
                        finalStatus = BackupReconciliationStatus.ManifestReadFailed;
                        finalNote = $"最終確認時の manifest.json 読み込みに失敗したため検証結果を確定できませんでした ({reErr})。";
                        log?.Invoke($"[バックアップ最終検証・最終確認読込失敗] {finalNote}");
                        verifiedIntactCount = passIntact;
                        verifiedIntactBytes = passBytes;
                        newFileCount = passNew;
                        break;
                    }

                    bool reExists = reStatus == ManifestShortReadStatus.Found;
                    manifestFileExists = reExists;
                    bool hadManifest = readStatus == ManifestShortReadStatus.Found;
                    bool manifestChangedConcurrently =
                        (reExists != hadManifest) ||
                        (reExists && !string.Equals(reSha, manifestSha, StringComparison.Ordinal));
                    if (manifestChangedConcurrently)
                    {
                        if (pass + 1 < maxReconcilePasses)
                        {
                            log?.Invoke($"[バックアップ最終検証・再照合] 検証中に manifest.json の並行更新を検知したため差分を再確認します (pass {pass + 2}/{maxReconcilePasses})。");
                            readStatus = reStatus;
                            manifestSha = reSha;
                            manifestRawBytes = reRawBytes;
                            continue;
                        }

                        // P2-01 (v1.2.15): 再検証上限に到達しても並行更新が継続していた場合は、
                        // 古い情報で正常完了 (Verified) やメモリ上書きを行わず、DeferredConcurrentUpdate として明示保留する。
                        finalStatus = BackupReconciliationStatus.DeferredConcurrentUpdate;
                        finalNote = $"バックアップ最終検証中に manifest.json の並行更新が再検証上限 ({maxReconcilePasses} 回) に達したため、最新情報との整合確認を保留しました。";
                        log?.Invoke($"[バックアップ最終検証・並行更新保留] {finalNote}");
                        verifiedIntactCount = passIntact;
                        verifiedIntactBytes = passBytes;
                        newFileCount = passNew;
                        break;
                    }
                }

                // P2-02 (v1.2.15): 最終結果を確定・反映する直前にも必ずキャンセル状態を再確認する
                ct.ThrowIfCancellationRequested();
                CommitAdoptedSnapshotsBrief(adoptedUpdates);
                verifiedIntactCount = passIntact;
                verifiedCorruptedCount = passCorrupted;
                verifiedMissingManifestEntries = passMissingManifestEntries;
                verifiedMismatchedManifestEntries = passMismatchedManifestEntries;
                verifiedIntactBytes = passBytes;
                newFileCount = passNew;

                bool manifestExpected = totalCandidates > 0 || summary.BackedUpCount > 0 || !string.IsNullOrWhiteSpace(summary.ManifestPath);
                if (!manifestFileExists && manifestExpected)
                {
                    finalStatus = BackupReconciliationStatus.ManifestMissing;
                    finalNote = passCorrupted > 0
                        ? $"バックアップ管理ファイル (manifest.json) が見つからず、実ファイル異常も {passCorrupted:N0} 件検出されました（健全確認済み: {passIntact:N0} 件）。"
                        : $"バックアップ対象ファイルが存在しますが、管理ファイル (manifest.json) が見つかりませんでした（健全確認済み: {passIntact:N0} 件）。";
                    log?.Invoke($"[バックアップ最終検証・管理ファイル消失] {finalNote}");
                }
                else if (passCorrupted > 0)
                {
                    finalStatus = BackupReconciliationStatus.BackupIntegrityFailed;
                    string extraManifestIssue = "";
                    if (passMismatchedManifestEntries > 0) extraManifestIssue += $"、管理情報不一致 {passMismatchedManifestEntries:N0} 件";
                    if (passMissingManifestEntries > 0) extraManifestIssue += $"、管理エントリ欠落 {passMissingManifestEntries:N0} 件";
                    finalNote = $"バックアップ実ファイルの検証で {passCorrupted:N0} 件の欠損または SHA-256 不一致{extraManifestIssue}を検出しました（健全確認済み: {passIntact:N0} 件）。";
                    log?.Invoke($"[バックアップ最終検証・整合性異常] {finalNote}");
                }
                else if (passMismatchedManifestEntries > 0)
                {
                    finalStatus = BackupReconciliationStatus.ManifestMismatch;
                    string missingSuffix = passMissingManifestEntries > 0 ? $"（欠落 {passMissingManifestEntries:N0} 件併発）" : "";
                    finalNote = $"バックアップ実ファイルは {passIntact:N0} 件健全ですが、manifest.json の記録と実ファイルの不一致を {passMismatchedManifestEntries:N0} 件検出しました{missingSuffix}。";
                    log?.Invoke($"[バックアップ最終検証・管理情報不一致] {finalNote}");
                }
                else if (passMissingManifestEntries > 0)
                {
                    finalStatus = BackupReconciliationStatus.ManifestIncomplete;
                    finalNote = $"バックアップ実ファイルは {passIntact:N0} 件健全ですが、manifest.json から {passMissingManifestEntries:N0} 件の管理エントリが欠落しています。";
                    log?.Invoke($"[バックアップ最終検証・管理情報欠落] {finalNote}");
                }
                else
                {
                    finalStatus = BackupReconciliationStatus.Verified;
                    finalNote = null;
                }
                break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            string cancelNote = $"キャンセルによりバックアップ最終整合検証を中断しました（中断前確認済み健全: {verifiedIntactCount:N0} 件）。";
            log?.Invoke($"[バックアップ最終検証中断] {cancelNote}");
            string canceledManifest = summary.ManifestPath;
            if (string.IsNullOrWhiteSpace(canceledManifest) && manifestFileExists)
            {
                canceledManifest = manifestPath;
            }
            return summary with
            {
                BackedUpCount = verifiedIntactCount,
                TotalBytes = verifiedIntactBytes,
                WasCanceled = true,
                ManifestPath = canceledManifest,
                ReconciliationStatus = BackupReconciliationStatus.Canceled,
                ReconciliationNote = cancelNote,
                CorruptedOrMissingCount = verifiedCorruptedCount,
                MissingManifestEntryCount = verifiedMissingManifestEntries,
                MismatchedManifestEntryCount = verifiedMismatchedManifestEntries
            };
        }

        string resolvedManifest = summary.ManifestPath;
        if (verifiedIntactCount > 0 && string.IsNullOrWhiteSpace(resolvedManifest) && !string.IsNullOrWhiteSpace(manifestPath) && (manifestFileExists || File.Exists(manifestPath)))
        {
            resolvedManifest = manifestPath;
        }
        return summary with
        {
            BackedUpCount = verifiedIntactCount,
            NewFileCount = Math.Min(summary.NewFileCount, newFileCount),
            TotalBytes = verifiedIntactBytes,
            ManifestPath = resolvedManifest,
            ReconciliationStatus = finalStatus,
            ReconciliationNote = finalNote,
            CorruptedOrMissingCount = verifiedCorruptedCount,
            MissingManifestEntryCount = verifiedMissingManifestEntries,
            MismatchedManifestEntryCount = verifiedMismatchedManifestEntries
        };
    }

    internal static string BuildTransferResultMetadataJson(
        UploadBackupSummary backupSummary,
        TransferResult result,
        FtpConnectionInfo connInfo)
    {
        var payload = new
        {
            recordedAtUtc = DateTime.UtcNow.ToString("O"),
            host = connInfo.Host,
            port = connInfo.Port,
            user = connInfo.User,
            encryption = connInfo.Encryption.ToString(),
            completed = result.Completed,
            skipped = result.Skipped,
            failed = result.Failed,
            canceled = result.CanceledCount,
            scanErrors = result.ScanErrorCount,
            wasCanceled = result.WasCanceled,
            authFailed = result.AuthFailed,
            securityRejected = result.SecurityRejected,
            fatalAbortReason = result.FatalAbortReason ?? "",
            unexpectedWorkerExceptionCount = result.UnexpectedWorkerExceptionCount,
            backupCheckedCount = backupSummary.CheckedCount,
            backupBackedUpCount = backupSummary.BackedUpCount,
            backupNewFileCount = backupSummary.NewFileCount,
            backupFailedCount = backupSummary.FailedCount,
            backupReconciliationStatus = backupSummary.ReconciliationStatus.ToString(),
            backupReconciliationNote = backupSummary.ReconciliationNote ?? "",
            backupCorruptedOrMissingCount = backupSummary.CorruptedOrMissingCount,
            backupMissingManifestEntryCount = backupSummary.MissingManifestEntryCount,
            backupMismatchedManifestEntryCount = backupSummary.MismatchedManifestEntryCount,
            performanceTotalSeconds = result.PerformanceReport != null ? Math.Round(result.PerformanceReport.TotalWallDuration.TotalSeconds, 3) : (double?)null,
            performanceAverageMBps = result.PerformanceReport != null ? Math.Round(result.PerformanceReport.AverageMBps, 3) : (double?)null,
            performancePeakMBps = result.PerformanceReport != null ? Math.Round(result.PerformanceReport.PeakObservedMBps, 3) : (double?)null,
            performanceAverageFilesPerSec = result.PerformanceReport != null ? Math.Round(result.PerformanceReport.AverageFilesPerSec, 3) : (double?)null,
            performanceMaxActiveWorkers = result.PerformanceReport?.MaxActiveWorkers,
            performanceOptimalWorkersCandidate = result.PerformanceReport?.OptimalWorkersCandidate,
            performanceSpeedImprovementBasis = result.PerformanceReport?.SpeedImprovementBasis ?? "",
            performanceRetriedBytes = result.PerformanceReport?.RetriedBytes,
            performanceDiscardedBytes = result.PerformanceReport?.DiscardedBytes,
            performanceScanErrorCount = result.PerformanceReport?.ScanErrorCount,
            performanceCanceledFiles = result.PerformanceReport?.CanceledFiles,
            performancePhaseWallSeconds = result.PerformanceReport?.PhaseWallDurations.ToDictionary(kv => kv.Key.ToString(), kv => Math.Round(kv.Value.TotalSeconds, 3)),
            performanceWorkerSubPhaseSeconds = result.PerformanceReport?.SubPhaseAccumulatedDurations.ToDictionary(kv => kv.Key.ToString(), kv => Math.Round(kv.Value.TotalSeconds, 3)),
            performanceOptimizationChangeCount = result.PerformanceReport?.OptimizationChangeCount,
            performanceCompressionSummary = result.PerformanceReport?.CompressionSummary ?? "",
            performanceCompression = result.PerformanceReport?.CompressionTelemetry?.ToJsonObject(),
            backupPerformance = result.PerformanceReport?.BuildBackupPerformanceJsonObject() ?? backupSummary.PerformanceReport?.BuildBackupPerformanceJsonObject()
        };
        return JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
    }

    private static void WriteTransferResultMetadata(
        UploadBackupSummary? backupSummary,
        TransferResult result,
        FtpConnectionInfo connInfo)
    {
        try
        {
            if (backupSummary == null || string.IsNullOrWhiteSpace(backupSummary.SnapshotDirectory)) return;
            if (!Directory.Exists(backupSummary.SnapshotDirectory)) return;

            object syncRoot = backupSummary.ManifestSyncRoot ?? new object();
            lock (syncRoot)
            {
                string resultPath = Path.Combine(backupSummary.SnapshotDirectory, "transfer_result.json");
                string json = BuildTransferResultMetadataJson(backupSummary, result, connInfo);
                string tmpPath = BuildIndependentLocalTempPath(resultPath);
                File.WriteAllText(tmpPath, json, new UTF8Encoding(false));
                File.Move(tmpPath, resultPath, overwrite: true);
            }
        }
        catch { }
    }

    /// <summary>
    /// P1-04 / P2-08: 実ファイルは {snapshotDir}\files\ 配下へ分離保存し、manifest.json / transfer_result.json との衝突を根絶。
    /// サイズ整合・SHA-256計算・マニフェスト保存のいずれも必須検証とし、失敗時はアップロードを安全中断する。
    /// </summary>
    private async Task<UploadBackupSummary> BackupExistingRemoteFilesBeforeUploadAsync(
        List<TransferJob> uploadJobs,
        int maxConcurrency,
        UploadBackupConfig config,
        string remoteBaseDir,
        Action<string> log,
        Action<int, int, int, string>? onBackupProgress,
        CancellationToken ct,
        UploadBatchOptimizationContext? batchOptCtx = null,
        bool enableAutoTurbo = false)
    {
        var connInfoSnapshot = _connInfo ?? throw new InvalidOperationException("サーバーに接続してください。");
        var profileSnapshot = _negotiatedProfile;
        var lockedEnc = _establishedEncryptionMode;
        int total = uploadJobs.Count;

        if (string.IsNullOrWhiteSpace(config.RootDirectory))
        {
            const string reason = "バックアップ先フォルダが指定されていません。";
            log($"[バックアップ失敗・安全中断] {reason}");
            return new UploadBackupSummary(true, "", 0, 0, 0, 0, 0, false, false, true, reason);
        }

        string trimmedRoot = config.RootDirectory.Trim();
        if (trimmedRoot.Contains('"') || trimmedRoot.Any(char.IsControl))
        {
            const string reason = "バックアップ先パスに使用できない文字（引用符や制御文字）が含まれています。";
            log($"[バックアップ失敗・安全中断] {reason}");
            return new UploadBackupSummary(true, "", 0, 0, 0, 0, 0, false, false, true, reason);
        }

        string fullRoot;
        try
        {
            fullRoot = Path.GetFullPath(trimmedRoot);
            if (File.Exists(fullRoot))
            {
                throw new IOException($"バックアップ先に同名のファイルが存在します: {fullRoot}");
            }
            ValidateNoReparsePointFromRoot(fullRoot);
            Directory.CreateDirectory(fullRoot);

            string? driveRoot = Path.GetPathRoot(fullRoot);
            if (!string.IsNullOrWhiteSpace(driveRoot) &&
                driveRoot.Length >= 2 &&
                char.IsLetter(driveRoot[0]) &&
                driveRoot[1] == ':')
            {
                var di = new DriveInfo(driveRoot);
                if (di.IsReady && di.AvailableFreeSpace < 20L * 1024 * 1024)
                {
                    throw new IOException($"バックアップ先ドライブの空き容量が不足しています (空き: {di.AvailableFreeSpace / (1024 * 1024)} MB)");
                }
            }
        }
        catch (Exception ex)
        {
            log($"[バックアップ失敗・安全中断] {ex.Message}");
            return new UploadBackupSummary(true, "", 0, 0, 0, 0, 0, false, false, true, ex.Message);
        }

        string rawSite = string.IsNullOrWhiteSpace(config.SiteLabel) ? connInfoSnapshot.Host : config.SiteLabel.Trim();
        string safeSite = SanitizeWindowsSegmentWithHash(rawSite, PlatformServices.PathService.GetPortableInvalidFileNameChars(), preserveExtension: false);
        // P1-06: 複数プロセス同時起動でもバックアップ保存先が衝突しないよう転送単位の一意ID(8桁GUID)を付与
        string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string uniqueId = Guid.NewGuid().ToString("N")[..8];
        string snapshotDir = Path.GetFullPath(Path.Combine(fullRoot, safeSite, $"{timestamp}_{uniqueId}"));
        while (Directory.Exists(snapshotDir))
        {
            snapshotDir = Path.GetFullPath(Path.Combine(fullRoot, safeSite, $"{timestamp}_{Guid.NewGuid():N}"[..24]));
        }
        string rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        if (!snapshotDir.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            const string reason = "安全でないバックアップ先パスが検出されました。";
            log($"[バックアップ失敗・安全中断] {reason}");
            return new UploadBackupSummary(true, "", 0, 0, 0, 0, 0, false, false, true, reason);
        }

        // P1-04 / P2-02: 実バックアップファイルは専用の files/ サブフォルダへ完全分離し、
        // フォルダ階層ごとの対応マッパー(backupDirMapper)で /App vs /app や /data:a vs /data_a_4abbbad1 の統合を防止
        string filesDir = Path.Combine(snapshotDir, "files");
        var manifestSyncRoot = new object();
        var usedBackupPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var backupDirMapper = new RemoteDirectoryLocalPathMapper(filesDir);

        var preparedBackupTargets = new List<(string RemotePath, string DestPath, bool RenamedForWindows)>(uploadJobs.Count);
        var seenRemote = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var job in uploadJobs)
            {
                if (!seenRemote.Add(job.RemotePath)) continue;
                string uniqueDest = BuildUniqueBackupDestinationPath(
                    filesDir, job.RemotePath, backupDirMapper, usedBackupPaths, log, out bool renamed);
                preparedBackupTargets.Add((job.RemotePath, uniqueDest, renamed));
            }
        }
        catch (Exception ex)
        {
            log($"[バックアップ失敗・安全中断] {ex.Message}");
            return new UploadBackupSummary(true, "", 0, 0, 0, 0, 0, false, false, true, ex.Message);
        }

        total = preparedBackupTargets.Count;
        log($"[バックアップ開始] 上書き対象 {total:N0} 件を確認・退避中 -> {snapshotDir}");
        onBackupProgress?.Invoke(0, 0, total, "");

        var channel = Channel.CreateUnbounded<(string RemotePath, string DestPath, bool RenamedForWindows)>(new UnboundedChannelOptions { SingleWriter = true });
        foreach (var target in preparedBackupTargets) channel.Writer.TryWrite(target);
        channel.Writer.Complete();

        var snapshots = new ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);
        int checkedCount = 0;
        int backedUpCount = 0;
        int newFileCount = 0;
        int failedCount = 0;
        long totalBytes = 0;
        int authFailedFlag = 0;
        string? firstFailureReason = null;

        string backupSiteKey = BuildSiteKey(connInfoSnapshot);
        int backupMaxCap = TransferConcurrencyPolicy.GetMaxWorkersForProtocol(connInfoSnapshot.Encryption);
        int? backupLearnedCap = _learnedConcurrencyCache.TryGetLearnedCap(backupSiteKey, out int bCap) ? bCap : null;
        AutoTurboConcurrencyController? backupTurbo = enableAutoTurbo
            ? new AutoTurboConcurrencyController(connInfoSnapshot.Encryption, total, learnedSiteCap: backupLearnedCap)
            : null;
        int fixedBackupWorkers = Math.Min(Math.Clamp(maxConcurrency, 1, backupMaxCap), total);
        using var backupCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var backupPerfMonitor = new TransferPerformanceMonitor(
            protocolName: connInfoSnapshot.Encryption.ToString(),
            direction: "Backup",
            autoTurboEnabled: enableAutoTurbo,
            backupEnabled: true,
            totalJobs: total,
            initialWorkers: backupTurbo?.CurrentLimit ?? fixedBackupWorkers);
        int initialBackupWorkers = backupTurbo?.CurrentLimit ?? fixedBackupWorkers;
        var backupCompDecision = TransferCompressionPolicy.EvaluateBatchCompression(
            EnableAutoCompression, connInfoSnapshot.Encryption, "Backup", uploadJobs, _siteCompressionCache, backupSiteKey, targetWorkers: initialBackupWorkers);

        FileSizeBucket estBkBucket = uploadJobs.Count > 0
            ? TransferPerformanceMonitor.ClassifyFileSize(uploadJobs.Sum(j => Math.Max(0, j.Size)) / Math.Max(1, uploadJobs.Count))
            : FileSizeBucket.Small;
        bool bkConfirmedComp = backupCompDecision.AttemptCompression &&
                               _siteCompressionCache.IsConfirmedCompressionSupported(backupSiteKey, connInfoSnapshot.Encryption);
        // P2-02 (v1.7.3): 同等並列数の有効な非圧縮実測ベースライン（MB/s・files/s・並列数）を優先参照
        double? bkBaseMBps = null;
        double? bkBaseFps = null;
        int? bkBaseWorkers = null;
        if (_siteCompressionCache.TryGetComparableUncompressedBaseline(
                backupSiteKey, connInfoSnapshot.Encryption, "Backup", estBkBucket, initialBackupWorkers, out var bkCompBase))
        {
            bkBaseMBps = bkCompBase.MBps;
            bkBaseFps = bkCompBase.FilesPerSec;
            bkBaseWorkers = bkCompBase.Workers;
        }
        else if (_sitePerformanceProfileCache.TryGetProfile(backupSiteKey, "Backup", true, estBkBucket, out var bkUncompProf, compressionActive: false) &&
                 SiteCompressionCapabilityCache.AreWorkersComparable(bkUncompProf.OptimalWorkers, initialBackupWorkers))
        {
            bkBaseMBps = bkUncompProf.AverageMBps;
            bkBaseFps = bkUncompProf.AverageFilesPerSec;
            bkBaseWorkers = bkUncompProf.OptimalWorkers;
        }

        int? backupLearnedOptimalHint = null;
        if (backupTurbo != null && uploadJobs.Count > 0)
        {
            if (_sitePerformanceProfileCache.TryGetProfile(backupSiteKey, "Backup", true, estBkBucket, out var savedBkProf, compressionActive: bkConfirmedComp))
            {
                backupLearnedOptimalHint = Math.Min(savedBkProf.OptimalWorkers, backupTurbo.EffectiveCeiling);
                log($"[⚡ バックアップ性能学習参照] 前回のバックアップ最適候補 {backupLearnedOptimalHint.Value}並列 ({savedBkProf.AverageMBps:0.00} MB/s) を参考に 5並列から安全加速します。");
            }
        }
        ThroughputAutoTurboOptimizer? backupThroughputOptimizer = backupTurbo != null
            ? ThroughputAutoTurboOptimizer.CreateForProduction(connInfoSnapshot.Encryption, learnedOptimalHint: backupLearnedOptimalHint)
            : null;

        // P2-01..P2-05 (v1.7.5): 単調増加 CompressionEpoch 付き状態遷移通知 ＋ 現在並列数での動的ベースライン再取得
        var backupCompTracker = new TransferCompressionRuntimeTracker(
            backupCompDecision,
            connInfoSnapshot.Encryption,
            "Backup",
            backupSiteKey,
            _siteCompressionCache,
            onTelemetryChanged: tel => backupPerfMonitor.SetCompressionTelemetry(tel),
            log: msg => log($"[バックアップ]{msg}"),
            uncompressedBaselineMBps: bkBaseMBps,
            uncompressedBaselineBucket: estBkBucket,
            uncompressedBaselineWorkers: bkBaseWorkers,
            defaultBucket: estBkBucket,
            uncompressedBaselineFilesPerSec: bkBaseFps,
            onCompressionModeTransitionChangedWithEpoch: (epoch, inProg) =>
            {
                backupPerfMonitor.NotifyCompressionEpochChanged(epoch);
                backupThroughputOptimizer?.NotifyCompressionModeChanged(backupPerfMonitor.Elapsed.TotalSeconds, transitionInProgress: inProg, compressionEpoch: epoch);
            },
            dynamicUncompressedBaselineResolver: (bucket, workers) =>
            {
                if (_siteCompressionCache.TryGetComparableUncompressedBaseline(backupSiteKey, connInfoSnapshot.Encryption, "Backup", bucket, workers, out var dynBase))
                    return dynBase;
                if (_sitePerformanceProfileCache.TryGetProfile(backupSiteKey, "Backup", true, bucket, out var dynProf, compressionActive: false) &&
                    SiteCompressionCapabilityCache.AreWorkersComparable(dynProf.OptimalWorkers, workers))
                    return new CompressionConditionBaseline(dynProf.AverageMBps, dynProf.AverageFilesPerSec, dynProf.OptimalWorkers, bucket, dynProf.MeasuredAtUtc);
                return null;
            });

        var backupPoolCounters = new WorkerPoolRuntimeCounters(
            onProcessingWorkersChanged: null,
            onWorkerExited: exitedWid => backupCompTracker.MarkWorkerExited(exitedWid),
            elapsedProvider: () => backupPerfMonitor.Elapsed,
            onProcessingWorkersChangedSequenced: (seq, sec, proc) => backupPerfMonitor.RecordProcessingWorkersChangedSequenced(seq, sec, proc));

        void NotifyBackupThrottle(string reason, ConcurrencyErrorSeverity severity)
        {
            backupPerfMonitor.RecordThrottleHit();
            if (severity == ConcurrencyErrorSeverity.None) return;
            backupPerfMonitor.ResetPerformanceWindowBaseline(backupPoolCounters.ProcessingWorkers);
            backupCompTracker.NotifyNonEvaluatedWindowReset();
            if (backupTurbo == null) return;
            int liveCount = backupPoolCounters.ProcessingWorkers > 0 ? backupPoolCounters.ProcessingWorkers : (backupPoolCounters.ActiveWorkers > 0 ? backupPoolCounters.ActiveWorkers : backupTurbo.CurrentLimit);
            var adj = backupTurbo.RecordThrottleSignal(severity, liveCount);
            backupThroughputOptimizer?.NotifyServerThrottleOrSafetyBackoff(
                backupPerfMonitor.Elapsed.TotalSeconds, adj.NewLimit,
                Interlocked.Read(ref totalBytes), Volatile.Read(ref backedUpCount));
            if (adj.ShouldPersistLearnedCap)
            {
                _learnedConcurrencyCache.RecordLearnedCap(backupSiteKey, adj.NewLimit);
            }
            if (adj.Applied)
            {
                string kindTag = adj.ShouldPersistLearnedCap ? "上限学習" : "一時減速";
                log($"[⚡ Auto-Turbo バックアップ{kindTag}] {reason} を検知したため並列数を {adj.PreviousLimit} → {adj.NewLimit} へ調整しました。");
            }
        }

        async Task WaitBackupGlobalThrottleTrackedAsync(CancellationToken tok)
        {
            var sw = Stopwatch.StartNew();
            await WaitIfGloballyThrottledAsync(tok);
            sw.Stop();
            if (sw.Elapsed >= TimeSpan.FromMilliseconds(10))
            {
                backupPerfMonitor.RecordThrottleWait(sw.Elapsed);
            }
        }

        long lastBackupPeriodicEvalTicks = 0;
        var backupPoolSummary = await AutoTurboConcurrencyController.RunManagedWorkerPoolWithSlotAsync<(string RemotePath, string DestPath, bool RenamedForWindows), IRemoteStorageClient>(
            jobReader: channel.Reader,
            totalJobCount: total,
            fixedMaxWorkers: fixedBackupWorkers,
            controller: backupTurbo,
            waitIfGloballyThrottledAsync: WaitBackupGlobalThrottleTrackedAsync,
            connectWorkerAsync: (workerIdx, _, tok) => ConnectWorkerWithRetryAsync(
                connInfoSnapshot, profileSnapshot, lockedEnc, workerIdx, log, tok,
                onThrottleDetected: NotifyBackupThrottle,
                shouldAbortOnThrottle: backupTurbo != null ? () => backupTurbo.ShouldAbortConnectingWorker(workerIdx) : null,
                waitIfThrottledAsync: WaitBackupGlobalThrottleTrackedAsync,
                shouldAbortBeforeAttempt: backupTurbo != null ? () => backupTurbo.TryCancelConnectingIfExcess(workerIdx) : null,
                shouldPreferCompression: () => backupCompTracker.ShouldUseCompressionForNewConnection() && connInfoSnapshot.Encryption.IsSftp(),
                shouldPreferDownloadCompression: () => backupCompTracker.ShouldUseCompressionForNewConnection() && connInfoSnapshot.Encryption.IsWebDav(),
                onCompressionFallback: reason => backupCompTracker.RecordFallback(reason, workerIdx),
                onDownloadCompressionObservedDetailed: (enc, wireB, plainB, reqComp) => backupCompTracker.ObserveWebDavDownloadTransfer(enc, wireB, plainB, reqComp),
                onAppliedStandardSwitch: () => backupCompTracker.RecordAppliedStandardSwitch(workerIdx),
                onConnectedClient: (cli, requestedComp, wIdx, attemptId) =>
                {
                    if (connInfoSnapshot.Encryption.IsSftp())
                    {
                        backupCompTracker.ObserveSftpConnectionNegotiated(requestedComp, cli.IsCompressionActive, cli.NegotiatedCompressionAlgorithm, wIdx, attemptId);
                    }
                },
                tryBeginSftpCompressedConnect: () =>
                {
                    if (!connInfoSnapshot.Encryption.IsSftp()) return (false, 0L);
                    bool ok = backupCompTracker.TryBeginCompressedConnectAttempt(out long aid);
                    return (ok, aid);
                },
                onEndSftpCompressedConnect: aid => backupCompTracker.EndCompressedConnectAttempt(aid),
                tryBeginWebDavCompressedRequest: () => connInfoSnapshot.Encryption.IsWebDav() && backupCompTracker.TryBeginWebDavCompressedRequest(),
                onEndWebDavCompressedRequest: () => backupCompTracker.EndWebDavCompressedRequest()),
            disposeClientAsync: (c, _) => c.DisposeAsync(),
            processJobAsync: async (workerIdx, clientSlot, target, tok) =>
            {
                bool didBackup = false;
                long backedBytes = 0;
                long reportedBackupStreamBytes = 0;
                BackupFileSnapshot? snap = null;

                    RetryExecutionResult retryRes;
                    try
                    {
                    retryRes = await ExecuteWithRetryDetailedAsync(
                        async token =>
                        {
                            didBackup = false;
                            backedBytes = 0;
                            snap = null;
                            long prevBkRep = Interlocked.Exchange(ref reportedBackupStreamBytes, 0);
                            if (prevBkRep > 0)
                            {
                                Interlocked.Add(ref totalBytes, -prevBkRep);
                                backupPerfMonitor.RecordBytesProgress(-prevBkRep);
                                backupPerfMonitor.RecordRetriedBytes(prevBkRep);
                            }
                            var workerClient = clientSlot.Current;
                            if (workerClient == null || !workerClient.IsConnected)
                            {
                                throw new IOException("バックアップ用ワーカー接続が切断されているため、共通再接続管理へ委譲します。");
                            }
                            // P2-01 (v1.7.3): 圧縮解除による再接続は共通再接続管理 (ExecuteWithRetryDetailedAsync) へ完全統合済み

                            RemoteFileExistence existence;
                            if (batchOptCtx != null && batchOptCtx.TryGetGuaranteedNotFoundFromCache(target.RemotePath, isManagedInternalTempFile: false))
                                existence = RemoteFileExistence.NotFound;
                            else
                                existence = await CheckRemoteFileExistsThreeStateAsync(workerClient, target.RemotePath, token);
                            if (existence == RemoteFileExistence.DirectoryConflict)
                            {
                                throw new NonRetryableTransferException(
                                    SafeUploadOutcome.RecoveryRequired,
                                    $"アップロード先に同名のディレクトリが存在するためファイルとしてバックアップ・上書きできません: {target.RemotePath}");
                            }
                            if (existence == RemoteFileExistence.Unknown)
                            {
                                throw new IOException($"サーバー上のファイル存在確認が確定できませんでした（安全のため保護停止）: {target.RemotePath}");
                            }
                            if (existence == RemoteFileExistence.NotFound)
                            {
                                snap = new BackupFileSnapshot(
                                    RemotePath: target.RemotePath,
                                    RemoteExisted: false,
                                    RemoteSize: -1,
                                    RemoteModifiedUtc: DateTime.MinValue,
                                    BackupLocalPath: "",
                                    RelativeBackupPath: "",
                                    Sha256: "",
                                    RenamedForWindows: false);
                                return;
                            }

                            long remoteSize = -1;
                            DateTime remoteModUtc = DateTime.MinValue;
                            try { remoteSize = await workerClient.GetFileSizeAsync(target.RemotePath, token); } catch { }
                            try { remoteModUtc = await workerClient.GetModifiedTimeUtcAsync(target.RemotePath, token); } catch { }

                            string destPath = target.DestPath;
                            ValidateNoReparsePointInPathHierarchy(fullRoot, destPath);

                            if (Directory.Exists(destPath))
                            {
                                throw new IOException($"バックアップ先に同名のフォルダが存在します: {destPath}");
                            }

                            string? parentDir = Path.GetDirectoryName(destPath);
                            if (!string.IsNullOrEmpty(parentDir))
                            {
                                if (File.Exists(parentDir))
                                {
                                    throw new IOException($"バックアップ先フォルダと同名のファイルが存在します: {parentDir}");
                                }
                                Directory.CreateDirectory(parentDir);
                                ValidateNoReparsePointInPathHierarchy(fullRoot, parentDir);
                            }

                            string tmpPath = BuildIndependentLocalTempPath(destPath);
                            var backupStreamProgress = new SyncProgress<FtpProgress>(p =>
                            {
                                long transferred = Math.Max(0, p.TransferredBytes);
                                long prev = Interlocked.Read(ref reportedBackupStreamBytes);
                                if (transferred > prev)
                                {
                                    long delta = transferred - prev;
                                    if (Interlocked.CompareExchange(ref reportedBackupStreamBytes, transferred, prev) == prev)
                                    {
                                        Interlocked.Add(ref totalBytes, delta);
                                        backupPerfMonitor.RecordBytesProgress(delta);
                                        backupPerfMonitor.RecordActiveWorkersSample(backupPoolCounters.ProcessingWorkers);
                                        if (backupTurbo == null || backupThroughputOptimizer != null)
                                        {
                                            long nowT = DateTime.UtcNow.Ticks;
                                            long prevT = Interlocked.Read(ref lastBackupPeriodicEvalTicks);
                                            if ((nowT - prevT) >= TimeSpan.FromSeconds(1).Ticks &&
                                                Interlocked.CompareExchange(ref lastBackupPeriodicEvalTicks, nowT, prevT) == prevT)
                                            {
                                                backupPoolCounters.RequestThroughputEvaluation();
                                            }
                                        }
                                    }
                                }
                            });
                            try
                            {
                                var status = workerClient is WebDavRemoteStorageClient bkWebDavClient
                                    ? await bkWebDavClient.DownloadFileCoreAsync(tmpPath, target.RemotePath, remoteSize, backupStreamProgress, token)
                                    : await workerClient.DownloadFileAsync(tmpPath, target.RemotePath, backupStreamProgress, token);

                                if (status != FtpStatus.Success)
                                {
                                    throw new IOException($"バックアップ退避ダウンロードに失敗しました ({status}): {target.RemotePath}");
                                }

                                // P2-08: バックアップ実ファイルのサイズ整合性と SHA-256 計算を必須検証
                                using var _bkCommitScope = backupPerfMonitor.MeasureWorkerSubPhase(TransferPhaseKind.CommitAndSwap);
                                long downloadedSize = new FileInfo(tmpPath).Length;
                                if (remoteSize >= 0 && downloadedSize != remoteSize)
                                {
                                    throw new IOException($"バックアップサイズ不一致を検知しました (サーバー: {remoteSize} / 取得: {downloadedSize}): {target.RemotePath}");
                                }

                                ValidateNoReparsePointInPathHierarchy(fullRoot, destPath);
                                File.Move(tmpPath, destPath, overwrite: true);
                                backedBytes = new FileInfo(destPath).Length;
                                string sha = ComputeFileSha256Strict(destPath);
                                string relPath = Path.GetRelativePath(snapshotDir, destPath).Replace('\\', '/');
                                snap = new BackupFileSnapshot(
                                    RemotePath: target.RemotePath,
                                    RemoteExisted: true,
                                    RemoteSize: remoteSize >= 0 ? remoteSize : backedBytes,
                                    RemoteModifiedUtc: remoteModUtc,
                                    BackupLocalPath: destPath,
                                    RelativeBackupPath: relPath,
                                    Sha256: sha,
                                    RenamedForWindows: target.RenamedForWindows);
                                didBackup = true;
                            }
                            catch
                            {
                                TryDeleteFile(tmpPath);
                                throw;
                            }
                            finally
                            {
                                backupStreamProgress.Complete();
                            }
                        },
                        async token =>
                        {
                            await clientSlot.DisposeCurrentAsync();
                            long bkAttemptId = 0;
                            bool reqBkSftpComp = false;
                            try
                            {
                                if (connInfoSnapshot.Encryption.IsSftp())
                                {
                                    reqBkSftpComp = backupCompTracker.TryBeginCompressedConnectAttempt(out bkAttemptId);
                                }
                                bool useBkDavComp = backupCompTracker.ShouldUseCompressionForNewConnection() && connInfoSnapshot.Encryption.IsWebDav();
                                var fresh = CreateClient(
                                    connInfoSnapshot,
                                    preferCompression: reqBkSftpComp,
                                    preferDownloadCompression: useBkDavComp,
                                    onCompressionFallback: reason => backupCompTracker.RecordFallback(reason, workerIdx, bkAttemptId),
                                    onDownloadCompressionObservedDetailed: (enc, wireB, plainB, reqComp) => backupCompTracker.ObserveWebDavDownloadTransfer(enc, wireB, plainB, reqComp),
                                    shouldAllowDownloadCompression: () => backupCompTracker.ShouldUseCompressionForNewConnection() && connInfoSnapshot.Encryption.IsWebDav(),
                                    onAppliedStandardSwitch: () => backupCompTracker.RecordAppliedStandardSwitch(workerIdx),
                                    tryBeginWebDavCompressedRequest: () => connInfoSnapshot.Encryption.IsWebDav() && backupCompTracker.TryBeginWebDavCompressedRequest(),
                                    onEndWebDavCompressedRequest: () => backupCompTracker.EndWebDavCompressedRequest());
                                await clientSlot.ReplaceAsync(fresh);
                                await ConnectClientAsync(fresh, connInfoSnapshot, profileSnapshot, token, lockedEnc, log: log);
                                if (connInfoSnapshot.Encryption.IsSftp())
                                {
                                    backupCompTracker.ObserveSftpConnectionNegotiated(reqBkSftpComp, fresh.IsCompressionActive, fresh.NegotiatedCompressionAlgorithm, workerIdx, bkAttemptId);
                                    bkAttemptId = 0;
                                }
                            }
                            finally
                            {
                                if (bkAttemptId > 0) backupCompTracker.EndCompressedConnectAttempt(bkAttemptId);
                            }
                        },
                        $"[Backup] {target.RemotePath}",
                        log,
                        tok,
                        onThrottleDetectedWithSeverity: NotifyBackupThrottle,
                        onReconnectStateChanged: isReconnecting =>
                        {
                            backupPoolCounters.MarkReconnecting(workerIdx, isReconnecting);
                            if (backupTurbo == null)
                            {
                                backupPerfMonitor.ResetPerformanceWindowBaseline(backupPoolCounters.ProcessingWorkers);
                                backupCompTracker.NotifyNonEvaluatedWindowReset();
                                return;
                            }
                            if (isReconnecting) backupTurbo.MarkWorkerReconnecting(workerIdx);
                            else backupTurbo.MarkWorkerConnected(workerIdx);
                        },
                        waitIfGloballyThrottledAsync: WaitBackupGlobalThrottleTrackedAsync,
                        shouldAbortReconnectForLimit: backupTurbo != null ? () => backupTurbo.TryRetireIfExcessWorker(workerIdx) : null,
                        isClientConnected: () => clientSlot.Current?.IsConnected == true,
                        onRetryAttempt: () => backupPerfMonitor.RecordRetry(),
                        onReconnectAttempt: () => backupPerfMonitor.RecordReconnect(),
                        shouldReconnectForModeSwitch: () =>
                            connInfoSnapshot.Encryption.IsSftp() &&
                            clientSlot.Current is { IsConnected: true, IsCompressionActive: true } &&
                            !backupCompTracker.ShouldUseCompressionForNewConnection(),
                        onModeSwitchReconnectCompleted: () => backupCompTracker.RecordAppliedStandardSwitch(workerIdx));
                    }
                    catch (OperationCanceledException)
                    {
                        long canceledBkPartial = Interlocked.Exchange(ref reportedBackupStreamBytes, 0);
                        if (canceledBkPartial > 0)
                        {
                            Interlocked.Add(ref totalBytes, -canceledBkPartial);
                            backupPerfMonitor.RecordBytesProgress(-canceledBkPartial);
                            backupPerfMonitor.RecordDiscardedBytes(canceledBkPartial);
                        }
                        throw;
                    }

                    bool success = retryRes.Success;
                    string? lastErr = retryRes.LastError;
                    bool isAuthFatal = retryRes.IsAuthFatal;
                    bool isSecurityRejected = retryRes.IsSecurityRejected;
                    if (retryRes.AbortedByLimitForRequeue)
                    {
                        long prevBkRep = Interlocked.Exchange(ref reportedBackupStreamBytes, 0);
                        if (prevBkRep > 0)
                        {
                            Interlocked.Add(ref totalBytes, -prevBkRep);
                            backupPerfMonitor.RecordBytesProgress(-prevBkRep);
                            backupPerfMonitor.RecordRetriedBytes(prevBkRep);
                        }
                        return new WorkerJobResult<IRemoteStorageClient>(
                            UpdatedClient: clientSlot.Current,
                            CompletedForRampUp: false,
                            IsAuthFatal: false,
                            RequeueJob: true);
                    }

                    if (success)
                    {
                        if (snap != null) snapshots[target.RemotePath] = snap;
                        Interlocked.Increment(ref checkedCount);
                        if (didBackup)
                        {
                            long alreadyRep = Interlocked.Read(ref reportedBackupStreamBytes);
                            long remBkBytes = backedBytes - alreadyRep;
                            if (remBkBytes > 0) Interlocked.Add(ref totalBytes, remBkBytes);
                            Interlocked.Increment(ref backedUpCount);
                            backupPerfMonitor.RecordFileCompleted(backedBytes, alreadyRep);
                            backupPerfMonitor.RecordActiveWorkersSample(backupPoolCounters.ProcessingWorkers);
                        }
                        else
                        {
                            long prevBkRep = Interlocked.Exchange(ref reportedBackupStreamBytes, 0);
                            if (prevBkRep > 0)
                            {
                                Interlocked.Add(ref totalBytes, -prevBkRep);
                                backupPerfMonitor.RecordBytesProgress(-prevBkRep);
                            }
                            Interlocked.Increment(ref newFileCount);
                        }
                        onBackupProgress?.Invoke(
                            Volatile.Read(ref checkedCount),
                            Volatile.Read(ref backedUpCount),
                            total,
                            target.RemotePath);
                    }
                    else
                    {
                        long prevBkRep = Interlocked.Exchange(ref reportedBackupStreamBytes, 0);
                        if (prevBkRep > 0)
                        {
                            Interlocked.Add(ref totalBytes, -prevBkRep);
                            backupPerfMonitor.RecordBytesProgress(-prevBkRep);
                            backupPerfMonitor.RecordDiscardedBytes(prevBkRep);
                        }
                        Interlocked.Increment(ref failedCount);
                        Interlocked.CompareExchange(ref firstFailureReason, $"{target.RemotePath}: {lastErr ?? "不明なエラー"}", null);
                        if (isAuthFatal)
                        {
                            Interlocked.Exchange(ref authFailedFlag, 1);
                        }
                        if (config.AbortOnBackupFailure || isAuthFatal || isSecurityRejected)
                        {
                            backupCts.Cancel();
                        }
                    }
                    return new WorkerJobResult<IRemoteStorageClient>(
                        UpdatedClient: clientSlot.Current,
                        CompletedForRampUp: success && didBackup,
                        IsAuthFatal: isAuthFatal,
                        AuthFatalMessage: lastErr,
                        IsSecurityRejected: isSecurityRejected,
                        SecurityRejectedMessage: isSecurityRejected ? lastErr : null);
            },
            onAuthFatal: msg =>
            {
                Interlocked.Exchange(ref authFailedFlag, 1);
                Interlocked.CompareExchange(ref firstFailureReason, msg, null);
                log($"[致命的・バックアップ認証エラー] {msg}");
                backupCts.Cancel();
            },
            onSecurityRejected: msg =>
            {
                Interlocked.CompareExchange(ref firstFailureReason, msg, null);
                log($"[安全停止・バックアップセキュリティ拒否] {msg}");
                if (config.AbortOnBackupFailure) backupCts.Cancel();
            },
            onRampUp: newLim =>
            {
                if (backupThroughputOptimizer == null)
                {
                    log($"[⚡ Auto-Turbo バックアップ加速] 並列数を {newLim} 並列へ引き上げました。");
                }
            },
            ct: backupCts.Token,
            onUnexpectedWorkerException: (wid, ex) =>
            {
                Interlocked.Increment(ref failedCount);
                Interlocked.CompareExchange(ref firstFailureReason, $"バックアップワーカー#{wid + 1}異常: {ex.Message}", null);
                log($"[バックアップワーカー#{wid + 1} 予期しない例外] {ex.Message}");
                if (config.AbortOnBackupFailure) backupCts.Cancel();
            },
            runtimeCounters: backupPoolCounters,
            isGlobalThrottleActive: () => Interlocked.Read(ref _globalThrottleUntilTicks) > DateTime.UtcNow.Ticks,
            onWorkerConnectDuration: dur => backupPerfMonitor.AddWorkerSubPhaseDuration(TransferPhaseKind.ServerConnect, dur),
            onEvaluateThroughputProposal: (backupTurbo != null && backupThroughputOptimizer != null)
                ? (curLimit, procWorkers, remJobs) =>
                {
                    bool inStab = backupThroughputOptimizer.IsInStabilizationDelay(backupPerfMonitor.Elapsed.TotalSeconds) || backupCompTracker.IsTransitioningCompression;
                    if (inStab)
                    {
                        backupCompTracker.NotifyNonEvaluatedWindowReset();
                    }
                    long bkCompEpochNow = backupCompTracker.CompressionEpoch;
                    if (!backupPerfMonitor.TryConsumeAtomicPerformanceWindow(backupThroughputOptimizer.WindowDuration, procWorkers, forceResetOnly: inStab, out var atomicWin, expectedCompressionEpoch: bkCompEpochNow))
                    {
                        return null;
                    }
                    var proposal = backupThroughputOptimizer.ProposeFromAtomicWindow(
                        atomicWin, curLimit, backupTurbo.EffectiveCeiling, backupTurbo.HasLearnedCap, remJobs);
                    bool IsBkContextConsistent() =>
                        atomicWin.HasConsistentCompressionEpoch &&
                        !backupCompTracker.IsTransitioningCompression &&
                        backupCompTracker.CompressionEpoch == proposal.CompressionEpochAtProposal &&
                        backupThroughputOptimizer.CompressionEpoch == proposal.CompressionEpochAtProposal;

                    return new ManagedThroughputProposal(
                        HasAdjustmentRequest: proposal.Action != AutoTurboSpeedAction.None,
                        RequestedTargetWorkers: proposal.ProposedTargetWorkers,
                        RequiresLimitChange: proposal.RequiresLimitChange,
                        OnSafetyOutcome: (approved, appliedLim) =>
                        {
                            var finalDec = backupThroughputOptimizer.CommitProposalOutcome(
                                proposal, approved, appliedLim,
                                verifyStillCurrentSafetyState: () =>
                                    (!approved || backupTurbo.CurrentLimit == appliedLim) &&
                                    IsBkContextConsistent());
                            if (!string.IsNullOrWhiteSpace(finalDec.LogMessage) && (!finalDec.IsDetailedLogOnly || EnableDetailedPerformanceLog))
                            {
                                log($"[バックアップ]{finalDec.LogMessage}");
                            }
                            bool staleProposalRejected = proposal.Action != AutoTurboSpeedAction.None && finalDec.Action == AutoTurboSpeedAction.None;
                            if (!staleProposalRejected && IsBkContextConsistent() &&
                                atomicWin.DurationSec > 0.1 && (atomicWin.DeltaBytes > 0 || atomicWin.DeltaFiles > 0))
                            {
                                double bkWinMBps = atomicWin.DeltaBytes / (1024.0 * 1024.0) / atomicWin.DurationSec;
                                double bkWinFps = atomicWin.DeltaFiles / atomicWin.DurationSec;
                                bool safetyActive = !approved || backupTurbo.IsInTemporaryBackoffCooldown ||
                                                    Interlocked.Read(ref _globalThrottleUntilTicks) > DateTime.UtcNow.Ticks;
                                backupCompTracker.EvaluateMeasuredPerformance(
                                    atomicWin.EndElapsedSec,
                                    bkWinMBps,
                                    finalDec.PhaseState,
                                    out _,
                                    currentBucket: atomicWin.DominantBucket,
                                    currentWorkers: appliedLim,
                                    windowWasSustained: proposal.WindowWasSustained,
                                    parallelAdjustmentOccurred: finalDec.Action != AutoTurboSpeedAction.None,
                                    safetyThrottleOrCooldownActive: safetyActive,
                                    measuredWindowFilesPerSec: bkWinFps,
                                    windowDurationSec: atomicWin.DurationSec,
                                    expectedCompressionEpoch: atomicWin.EndCompressionEpoch);
                            }
                            else
                            {
                                backupCompTracker.NotifyNonEvaluatedWindowReset();
                            }
                        },
                        IsContextStillValid: IsBkContextConsistent);
                }
                : null,
            onEvaluateManualCompressionWithRemaining: (backupTurbo == null)
                ? (manualLimit, procWorkers, remJobs) =>
                {
                    bool bkTrans = backupCompTracker.IsTransitioningCompression;
                    long bkCompEpochNow = backupCompTracker.CompressionEpoch;
                    if (bkTrans)
                    {
                        backupCompTracker.NotifyNonEvaluatedWindowReset();
                    }
                    if (!backupPerfMonitor.TryConsumeAtomicPerformanceWindow(TimeSpan.FromSeconds(5.0), procWorkers, forceResetOnly: bkTrans, out var manWin, expectedCompressionEpoch: bkCompEpochNow))
                    {
                        return;
                    }
                    bool epochConsistent = manWin.HasConsistentCompressionEpoch && manWin.EndCompressionEpoch == backupCompTracker.CompressionEpoch && !backupCompTracker.IsTransitioningCompression;
                    if (epochConsistent && manWin.DurationSec > 0.1 && (manWin.DeltaBytes > 0 || manWin.DeltaFiles > 0))
                    {
                        double bkWinMBps = manWin.DeltaBytes / (1024.0 * 1024.0) / manWin.DurationSec;
                        double bkWinFps = manWin.DeltaFiles / manWin.DurationSec;
                        bool safetyActive = Interlocked.Read(ref _globalThrottleUntilTicks) > DateTime.UtcNow.Ticks;
                        bool sustained = ThroughputAutoTurboOptimizer.IsManualLearningWindowSustained(manualLimit, manWin, remJobs);
                        backupCompTracker.EvaluateMeasuredPerformance(
                            manWin.EndElapsedSec, bkWinMBps, AutoTurboPhaseState.Manual, out _,
                            currentBucket: manWin.DominantBucket, currentWorkers: manualLimit,
                            windowWasSustained: sustained, parallelAdjustmentOccurred: false,
                            safetyThrottleOrCooldownActive: safetyActive,
                            measuredWindowFilesPerSec: bkWinFps,
                            windowDurationSec: manWin.DurationSec,
                            expectedCompressionEpoch: manWin.EndCompressionEpoch);
                    }
                    else
                    {
                        backupCompTracker.NotifyNonEvaluatedWindowReset();
                    }
                }
                : null);

        // P2-07 (v1.7.2): バックアップ完了時にランタイムトラッカーの確定最終状態をモニターへ完全同期
        backupPerfMonitor.SetCompressionTelemetry(backupCompTracker.BuildTelemetrySnapshot());

        int everConnectedBackupWorkers = backupPoolSummary.EverConnectedWorkers;
        bool wasCanceled = ct.IsCancellationRequested;
        bool authFailed = Volatile.Read(ref authFailedFlag) != 0 || backupPoolSummary.AuthFailed;
        int finalChecked = Volatile.Read(ref checkedCount);
        int finalBacked = Volatile.Read(ref backedUpCount);
        int finalNew = Volatile.Read(ref newFileCount);
        int finalFailed = Volatile.Read(ref failedCount);
        long finalBytes = Interlocked.Read(ref totalBytes);

        // P2-04 (v1.6.4): バックアップ専用の詳細性能レポートを必ず生成し、UploadBackupSummary 経由で最終レポートへ引き継ぐ
        var bkPerfReport = backupPerfMonitor.BuildFinalReport(
            finalTargetWorkers: backupTurbo?.CurrentLimit ?? fixedBackupWorkers,
            optimalWorkersCandidate: backupThroughputOptimizer?.BestWorkers,
            baselineInitialMBps: backupThroughputOptimizer?.BaselineMBps,
            optimalMBps: backupThroughputOptimizer?.BestMBps,
            speedImprovementPercent: backupThroughputOptimizer?.ComputeComparableImprovementPercent(),
            completedOverride: finalBacked,
            skippedOverride: finalNew,
            failedOverride: finalFailed,
            transferredBytesOverride: finalBytes,
            maxActiveWorkersOverride: Math.Max(backupPoolSummary.MaxConcurrentActive, backupPoolCounters.MaxConcurrentActive),
            canceledOverride: wasCanceled ? Math.Max(0, total - finalChecked - finalFailed) : 0,
            speedImprovementBasis: backupThroughputOptimizer?.SpeedImprovementBasis,
            optimizationChangeCount: backupThroughputOptimizer?.OptimizationChangeCount ?? 0);

        // P2-04 (v1.7.4): 失敗ゼロ・キャンセルゼロ・純粋圧縮/非圧縮状態かつ有効定常計測区間が存在する場合のみ学習保存
        // （転送全体の平均値や未計測の fixedBackupWorkers を代替保存しない）
        CompressionLearningState bkLearnState = backupCompTracker.LearningState;
        bool bkCleanFinished = finalBacked >= 5 && finalFailed == 0 && !wasCanceled && !authFailed && !backupPoolSummary.SecurityRejected;
        if (bkCleanFinished && bkLearnState != CompressionLearningState.Mixed)
        {
            if (backupThroughputOptimizer != null &&
                backupThroughputOptimizer.TryGetBestProfileSnapshot(out var bkBestBucket, out int bkBestW, out double bkBestMb, out double bkBestFps, out int bkSamples))
            {
                bool bkPureComp = bkLearnState == CompressionLearningState.PureCompressed;
                _sitePerformanceProfileCache.RecordProfile(new SitePerformanceProfile(
                    SiteKey: backupSiteKey,
                    Protocol: connInfoSnapshot.Encryption,
                    Direction: "Backup",
                    BackupEnabled: true,
                    DominantSizeBucket: bkBestBucket,
                    OptimalWorkers: bkBestW,
                    AverageMBps: bkBestMb,
                    AverageFilesPerSec: bkBestFps,
                    ConfidenceSamples: bkSamples,
                    MeasuredAtUtc: DateTime.UtcNow,
                    CompressionActive: bkPureComp));
                backupCompTracker.RecordFinalThroughputForLearning(bkBestBucket, bkBestMb, bkBestFps, bkBestW, allowFallbackWhenNoSteadyWindow: bkSamples >= 1);
            }
            else
            {
                backupCompTracker.RecordSteadyThroughputForLearning();
            }
        }

        // P2-08: マニフェスト保存失敗時は例外を握りつぶさず、安全中断とする
        string manifestPath = "";
        if (finalBacked > 0)
        {
            try
            {
                WriteBackupManifestStrict(snapshotDir, connInfoSnapshot, rawSite, remoteBaseDir, snapshots, manifestSyncRoot);
                manifestPath = Path.Combine(snapshotDir, "manifest.json");
            }
            catch (Exception ex)
            {
                string reason = $"バックアップ復元マニフェスト(manifest.json)の保存に失敗しました: {ex.Message}";
                log($"[バックアップ失敗・安全中断] {reason}");
                return new UploadBackupSummary(
                    true, snapshotDir, finalChecked, finalBacked, finalNew, Math.Max(1, finalFailed), finalBytes,
                    WasCanceled: false, AuthFailed: false, AbortedUpload: true, AbortReason: reason,
                    Snapshots: snapshots, ManifestPath: "", FilesDirectory: filesDir,
                    ManifestSyncRoot: manifestSyncRoot, UsedBackupLocalPaths: usedBackupPaths, DirectoryMapper: backupDirMapper,
                    PerformanceReport: bkPerfReport);
            }
        }

        if (wasCanceled)
        {
            log($"[バックアップ中断] ユーザーによりキャンセルされました (退避済み: {finalBacked:N0} 件)");
            return new UploadBackupSummary(
                true, finalBacked > 0 ? snapshotDir : "", finalChecked, finalBacked, finalNew, finalFailed, finalBytes,
                WasCanceled: true, AuthFailed: false, AbortedUpload: true, AbortReason: "キャンセルされました",
                Snapshots: snapshots, ManifestPath: manifestPath, FilesDirectory: filesDir,
                ManifestSyncRoot: manifestSyncRoot, UsedBackupLocalPaths: usedBackupPaths, DirectoryMapper: backupDirMapper,
                PerformanceReport: bkPerfReport);
        }

        if (authFailed)
        {
            const string reason = "530: 認証エラーのためバックアップおよびアップロードを中止しました";
            log($"[バックアップ失敗・安全中断] {reason}");
            return new UploadBackupSummary(
                true, finalBacked > 0 ? snapshotDir : "", finalChecked, finalBacked, finalNew, Math.Max(1, finalFailed), finalBytes,
                WasCanceled: false, AuthFailed: true, AbortedUpload: true, AbortReason: reason,
                Snapshots: snapshots, ManifestPath: manifestPath, FilesDirectory: filesDir,
                ManifestSyncRoot: manifestSyncRoot, UsedBackupLocalPaths: usedBackupPaths, DirectoryMapper: backupDirMapper,
                PerformanceReport: bkPerfReport);
        }

        if (backupPoolSummary.SecurityRejected)
        {
            string? secDetail = backupPoolSummary.SecurityRejectedMessage ?? backupPoolSummary.FatalErrorMessage;
            string reason = !string.IsNullOrWhiteSpace(secDetail)
                ? $"セキュリティ検証拒否のためバックアップおよびアップロードを安全停止しました: {secDetail}"
                : "セキュリティ検証拒否のためバックアップおよびアップロードを安全停止しました";
            log($"[バックアップ失敗・セキュリティ安全中断] {reason}");
            return new UploadBackupSummary(
                true, finalBacked > 0 || Directory.Exists(snapshotDir) ? snapshotDir : "", finalChecked, finalBacked, finalNew, Math.Max(1, Math.Max(finalFailed, total - finalChecked)), finalBytes,
                WasCanceled: false, AuthFailed: false, AbortedUpload: true, AbortReason: reason,
                Snapshots: snapshots, ManifestPath: manifestPath, FilesDirectory: filesDir,
                ManifestSyncRoot: manifestSyncRoot, UsedBackupLocalPaths: usedBackupPaths, DirectoryMapper: backupDirMapper,
                SecurityRejected: true,
                UnexpectedWorkerExceptionCount: backupPoolSummary.UnexpectedExceptions.Count,
                PerformanceReport: bkPerfReport);
        }

        if (Volatile.Read(ref everConnectedBackupWorkers) == 0)
        {
            string reason = !string.IsNullOrWhiteSpace(backupPoolSummary.FatalErrorMessage)
                ? $"バックアップ用のサーバー接続を確立できなかったためアップロードを中止しました ({backupPoolSummary.FatalErrorMessage})"
                : "バックアップ用のサーバー接続を確立できなかったためアップロードを中止しました";
            log($"[バックアップ失敗・安全中断] {reason}");
            return new UploadBackupSummary(
                true, "", finalChecked, finalBacked, finalNew, total, finalBytes,
                WasCanceled: false, AuthFailed: false, AbortedUpload: true, AbortReason: reason,
                Snapshots: snapshots, ManifestPath: manifestPath, FilesDirectory: filesDir,
                ManifestSyncRoot: manifestSyncRoot, UsedBackupLocalPaths: usedBackupPaths, DirectoryMapper: backupDirMapper,
                PerformanceReport: bkPerfReport);
        }

        if ((finalFailed > 0 || finalChecked < total) && config.AbortOnBackupFailure)
        {
            string reason = firstFailureReason ?? $"全対象ファイルの事前確認が完了しませんでした ({finalChecked:N0}/{total:N0})";
            log($"[バックアップ失敗・安全中断] 上書き保護のためアップロードを中止しました ({reason})");
            return new UploadBackupSummary(
                true, finalBacked > 0 || Directory.Exists(snapshotDir) ? snapshotDir : "", finalChecked, finalBacked, finalNew, Math.Max(finalFailed, total - finalChecked), finalBytes,
                WasCanceled: false, AuthFailed: false, AbortedUpload: true, AbortReason: reason,
                Snapshots: snapshots, ManifestPath: manifestPath, FilesDirectory: filesDir,
                ManifestSyncRoot: manifestSyncRoot, UsedBackupLocalPaths: usedBackupPaths, DirectoryMapper: backupDirMapper,
                SecurityRejected: false,
                UnexpectedWorkerExceptionCount: backupPoolSummary.UnexpectedExceptions.Count,
                PerformanceReport: bkPerfReport);
        }

        return BuildCompletedUploadBackupSummary(
            snapshotDir,
            filesDir,
            manifestPath,
            total,
            finalChecked,
            finalBacked,
            finalNew,
            finalFailed,
            finalBytes,
            firstFailureReason,
            snapshots,
            manifestSyncRoot,
            usedBackupPaths,
            backupDirMapper,
            log) with { PerformanceReport = bkPerfReport };
    }

    /// <summary>
    /// P2-01 (v1.5.5): バックアップ失敗時の継続設定が有効な場合でも、実際の失敗件数・未確認件数 (total - finalChecked) を
    /// 0 へ上書きせず正確に保持し、未確認・失敗が残っている場合に「既存ファイルなし」と誤案内しない。
    /// </summary>
    internal static UploadBackupSummary BuildCompletedUploadBackupSummary(
        string snapshotDir,
        string filesDir,
        string manifestPath,
        int totalTargets,
        int finalChecked,
        int finalBacked,
        int finalNew,
        int finalFailed,
        long finalBytes,
        string? firstFailureReason,
        ConcurrentDictionary<string, BackupFileSnapshot>? snapshots,
        object? manifestSyncRoot,
        HashSet<string>? usedBackupPaths,
        RemoteDirectoryLocalPathMapper? backupDirMapper,
        Action<string> log)
    {
        int unverifiedCount = Math.Max(0, totalTargets - finalChecked);
        int effectiveFailedCount = Math.Max(finalFailed, unverifiedCount);

        if (finalBacked == 0)
        {
            if (effectiveFailedCount > 0)
            {
                string detail = string.IsNullOrWhiteSpace(firstFailureReason) ? "" : $" ({firstFailureReason})";
                log($"[バックアップ完了・一部確認失敗] 退避成功 0 件 / 新規確認 {finalNew:N0} 件 / 確認・退避失敗 {effectiveFailedCount:N0} 件{detail}（継続設定によりアップロードへ進みます）");
            }
            else
            {
                log($"[バックアップ完了] サーバー上に既存ファイルはありませんでした (新規 {finalNew:N0} 件のため退避フォルダ作成なし)");
            }
            return new UploadBackupSummary(
                true, snapshotDir, finalChecked, 0, finalNew, effectiveFailedCount, 0,
                WasCanceled: false, AuthFailed: false, AbortedUpload: false, AbortReason: null,
                Snapshots: snapshots, ManifestPath: "", FilesDirectory: filesDir,
                ManifestSyncRoot: manifestSyncRoot, UsedBackupLocalPaths: usedBackupPaths, DirectoryMapper: backupDirMapper);
        }

        if (effectiveFailedCount > 0)
        {
            string detail = string.IsNullOrWhiteSpace(firstFailureReason) ? "" : $" ({firstFailureReason})";
            log($"[バックアップ完了・一部失敗あり] {finalBacked:N0} ファイル ({finalBytes:N0} bytes) を退避 / 確認・退避失敗 {effectiveFailedCount:N0} 件{detail} -> {filesDir} (manifest.json 保存確認済み)");
        }
        else
        {
            log($"[バックアップ完了] {finalBacked:N0} ファイル ({finalBytes:N0} bytes) を退避しました -> {filesDir} (manifest.json 保存確認済み)");
        }
        return new UploadBackupSummary(
            true, snapshotDir, finalChecked, finalBacked, finalNew, effectiveFailedCount, finalBytes,
            WasCanceled: false, AuthFailed: false, AbortedUpload: false, AbortReason: null,
            Snapshots: snapshots, ManifestPath: manifestPath, FilesDirectory: filesDir,
            ManifestSyncRoot: manifestSyncRoot, UsedBackupLocalPaths: usedBackupPaths, DirectoryMapper: backupDirMapper);
    }

    internal static long TryExtractTempFileSizeFromListing(IReadOnlyList<FtpListItem> listing, string tempName)
    {
        var entry = listing.FirstOrDefault(x => string.Equals(x.Name, tempName, StringComparison.Ordinal));
        if (entry != null && entry.Type == FtpObjectType.File && entry.Size >= 0)
        {
            return entry.Size;
        }
        return -2;
    }

    private static async Task<long> VerifyUploadedTempFileSizeAsync(
        IRemoteStorageClient client,
        string remoteDir,
        string tempRemote,
        CancellationToken ct)
        => await VerifyRemoteFileKindAndSizeAsync(client, remoteDir, tempRemote, isManagedInternalTempFile: true, ct);

    private static Task<long> VerifyRemoteFileKindAndSizeAsync(
        IRemoteStorageClient client,
        string remoteDir,
        string remotePath,
        bool isManagedInternalTempFile,
        CancellationToken ct)
        => client.VerifyFileKindAndSizeAsync(remoteDir, remotePath, isManagedInternalTempFile, ct);

    /// <summary>
    /// P2-01 (v1.2.9): SIZE とディレクトリ一覧フォールバックを一貫した 4 状態 (Succeeded / Unsupported / TransientError / Unknown) で
    /// 集約する構造化サイズプローブコア。
    /// ・SIZE またはフォールバック一覧のどちらかで一時的通信障害 (TransientError) が発生した場合は、
    ///   もう一方の Unsupported で上書きせず確実に TransientError を上位へ伝播する。
    /// </summary>
    internal static async Task<(long Size, RemoteMetadataProbeStatus Status)> ProbeFileSizeWithListFallbackCoreAsync(
        Func<CancellationToken, Task<(long Size, RemoteMetadataProbeStatus Status)>> probeSizeAsync,
        Func<CancellationToken, Task<FtpListItem[]>> listParentDirAsync,
        string leafName,
        CancellationToken ct)
    {
        var (sz, szStatus) = await probeSizeAsync(ct);
        if (szStatus == RemoteMetadataProbeStatus.Succeeded && sz >= 0)
        {
            return (sz, RemoteMetadataProbeStatus.Succeeded);
        }

        try
        {
            var listing = await listParentDirAsync(ct);
            var exact = listing?.FirstOrDefault(x => x != null && string.Equals(x.Name, leafName, StringComparison.Ordinal));
            if (exact != null && exact.Type == FtpObjectType.File)
            {
                if (exact.Size >= 0)
                {
                    return (exact.Size, RemoteMetadataProbeStatus.Succeeded);
                }
                // 通常ファイルは一覧で見つかったが一覧自体がサイズを含まない場合：SIZE の状態を維持（TransientError はそのまま伝播）
                return (-1L, szStatus == RemoteMetadataProbeStatus.TransientError
                    ? RemoteMetadataProbeStatus.TransientError
                    : (szStatus == RemoteMetadataProbeStatus.Unsupported
                        ? RemoteMetadataProbeStatus.Unsupported
                        : RemoteMetadataProbeStatus.Unknown));
            }
            return (-1L, szStatus == RemoteMetadataProbeStatus.TransientError
                ? RemoteMetadataProbeStatus.TransientError
                : RemoteMetadataProbeStatus.Unknown);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception listEx)
        {
            var listStatus = ClassifyMetadataProbeException(listEx);
            if (szStatus == RemoteMetadataProbeStatus.TransientError || listStatus == RemoteMetadataProbeStatus.TransientError)
            {
                return (-1L, RemoteMetadataProbeStatus.TransientError);
            }
            if (szStatus == RemoteMetadataProbeStatus.Unsupported && listStatus == RemoteMetadataProbeStatus.Unsupported)
            {
                return (-1L, RemoteMetadataProbeStatus.Unsupported);
            }
            return (-1L, RemoteMetadataProbeStatus.Unknown);
        }
    }

    internal static async Task<long> VerifyRemoteFileKindAndSizeFtpAsync(
        AsyncFtpClient client,
        string remoteDir,
        string remotePath,
        bool isManagedInternalTempFile,
        CancellationToken ct)
    {
        // P1-02 / P2-06: SIZE だけで通常ファイルと確定せず、先に対象が通常ファイル(RemoteFileExistence.Exists)であることを確認する
        var kindState = await CheckRemoteFileExistsThreeStateFtpAsync(client, remotePath, ct, isManagedInternalTempFile: isManagedInternalTempFile);
        if (kindState != RemoteFileExistence.Exists)
        {
            return -2; // 通常ファイル未確認（DirectoryConflict / Unknown / NotFound）
        }

        try
        {
            long sz = await client.GetFileSize(remotePath, -1, ct);
            if (sz >= 0) return sz;
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        // SIZE 非対応サーバーはディレクトリ一覧から通常ファイル(FtpObjectType.File)に限定してサイズを検証
        try
        {
            string leafName = remotePath[(remotePath.LastIndexOf('/') + 1)..];
            bool supportsMlstSz = false;
            try { supportsMlstSz = client.HasFeature(FtpCapability.MLST); } catch { }
            var (listing, _) = await GetFtpListingForExistenceCheckAsync(client, remoteDir, supportsMlstSz, ct);
            long listSz = TryExtractTempFileSizeFromListing(listing, leafName);
            if (listSz >= 0) return listSz;
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        return -1; // 通常ファイル確認済みだがサイズのみ取得不能
    }

    /// <summary>
    /// P1-02 / P2-07 / P2-08 / P2-16:
    /// 状態管理＋永続復旧ジャーナル＋再接続ロールバック付きアトミック安全アップロード。
    /// ・一時ファイル名を確定時点でクリーンアップ対象に登録（途中切断でも回収）
    /// ・一時ファイル送信＆サイズ確認の直後に beforeCommitSwapAsync（上書き直前の変更検知＆再退避）を実行
    /// ・切替失敗時は通信断でも別接続を再確立してロールバックを実行し、失敗時は復旧ジャーナルへ保持
    /// </summary>
    /// <summary>
    /// P1-03: 直接リネーム拒否から旧ファイル退避方式へ切り替える際の上書き確認・再バックアップ再実行と
    /// 退避対象サイズ更新ロジック（本番と自動テストの共通検証用）。
    /// </summary>
    internal static async Task<bool> ExecuteDirectToStagedFallbackGuardAsync(
        UploadJournalEntry journal,
        Func<CancellationToken, Task<bool>> tryDirectRenameAsync,
        Func<CancellationToken, Task>? beforeCommitSwapAsync,
        Func<CancellationToken, Task<long>> getLiveRemoteSizeAsync,
        Func<CancellationToken, Task> stageOldAndSwapAsync,
        CancellationToken ct)
    {
        if (beforeCommitSwapAsync != null)
        {
            await beforeCommitSwapAsync(ct);
        }

        if (await tryDirectRenameAsync(ct))
        {
            return true;
        }

        // 方式切替境界で必ず再検証・再バックアップを実行
        if (beforeCommitSwapAsync != null)
        {
            await beforeCommitSwapAsync(ct);
        }

        long liveOrigSize = await getLiveRemoteSizeAsync(ct);
        if (liveOrigSize >= 0 && liveOrigSize != journal.OriginalSize)
        {
            journal.OriginalSize = liveOrigSize;
        }

        await stageOldAndSwapAsync(ct);
        return true;
    }

    private sealed class TempIntegrityBeforeFinalSwapException : IOException
    {
        public TempIntegrityBeforeFinalSwapException(string message) : base(message) { }
    }

    /// <summary>
    /// P2-03 (v0.8.2): 同一アップロードバッチ内で「予約済み退避先パス」と
    /// 「このバッチが新規作成した退避フォルダか、バッチ前から既存だった退避フォルダか」を
    /// ワーカー間で排他共有するコンテキスト。
    /// ・新規作成が確定した退避フォルダでは、同一バッチ内の 2 件目以降の隠しファイル（.htaccess 等）も安全に退避できる。
    /// ・バッチ開始前から既に存在していた退避フォルダでは、全件で従来の厳格な隠しファイル保護(Unknown 停止)を維持する。
    /// </summary>
    internal sealed class RemoteArchiveBatchContext
    {
        public ConcurrentDictionary<string, byte> ReservedArchiveRemotePaths { get; } = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, bool> _directoryCreatedByBatch = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _dirLocks = new(StringComparer.Ordinal);

        public async Task<bool> EnsureDirectoryAndCheckCreatedByBatchAsync(
            string exactParentDir,
            Func<string, CancellationToken, Task<bool>> ensureDirOnceAsync,
            CancellationToken ct)
        {
            if (_directoryCreatedByBatch.TryGetValue(exactParentDir, out bool cachedCreated))
            {
                return cachedCreated;
            }

            var sem = _dirLocks.GetOrAdd(exactParentDir, _ => new SemaphoreSlim(1, 1));
            await sem.WaitAsync(ct);
            try
            {
                if (_directoryCreatedByBatch.TryGetValue(exactParentDir, out cachedCreated))
                {
                    return cachedCreated;
                }

                bool newlyCreated = await ensureDirOnceAsync(exactParentDir, ct);
                _directoryCreatedByBatch[exactParentDir] = newlyCreated;
                return newlyCreated;
            }
            finally
            {
                sem.Release();
            }
        }
    }

    internal sealed class SafeUploadRemoteOps
    {
        public required Func<string, CancellationToken, Task<long>> GetInitialOriginalSizeAsync { get; init; }
        public Func<CancellationToken, Task<RemoteFileExistence>>? ConfirmBeforeSwapWithExistenceAsync { get; init; }
        public Action? OnMainConfirmedNotFound { get; init; }
        public Func<long, CancellationToken, Task<(RemoteFileExistence Existence, long VerifiedSize)>>? EnsureBackupMatchesSizeBeforeStagingAsync { get; init; }
        public Func<string, long, CancellationToken, Task>? BackupStagedOldBeforeFinalSwapAsync { get; init; }
        public Func<bool>? VerifyLocalBackupStillIntactBeforeSwap { get; init; }
        public Func<(LocalBackupRequirement Requirement, string BackupLocalPath, string Sha256, long Size)>? GetCurrentLocalBackupMetadata { get; init; }
        public Func<(string SnapshotDir, string ManifestPath)>? GetCurrentLocalBackupSnapshotLocation { get; init; }
        public Func<string, CancellationToken, Task<long>>? VerifyPublishedMainSizeAsync { get; init; }
        public Func<string, string, long, CancellationToken, Task<bool?>>? VerifyPublishedMatchesLocalPrefixAsync { get; init; }
        public Func<CancellationToken, Task<bool>>? VerifyApprovedExistingVersionStillMatchesAsync { get; init; }
        public bool PreferTwoStageOverwriteStaging { get; init; }
        public required Func<string, string, CancellationToken, Task<FtpStatus>> UploadTempAsync { get; init; }
        public required Func<string, string, CancellationToken, Task<long>> VerifyUploadedTempSizeAsync { get; init; }
        public required Func<string, string, CancellationToken, Task> RenameAsync { get; init; }
        public required Func<string, string, long, Task<(bool ConfirmedSuccess, bool ConfirmedTempStillExists)>> VerifyDirectSwapOutcomeAsync { get; init; }
        public required Func<CancellationToken, Task> EnsureConnectedAsync { get; init; }
        public required Func<string, CancellationToken, Task<RemoteFileExistence>> CheckMainExistsAsync { get; init; }
        public Func<string, CancellationToken, Task<RemoteFileExistence>>? CheckTempExistsAsync { get; init; }
        public required Func<string, CancellationToken, Task<long>> GetVerifiedRemoteSizeAsync { get; init; }
        public required Func<string, string, Task<OldStageConfirmation>> ConfirmOldStagedAsync { get; init; }
        public required Func<string, CancellationToken, Task<bool>> DeleteOldAndVerifyGoneAsync { get; init; }
        public required Func<string, string, long, Task<RollbackOutcome>> TryRollbackOldAsync { get; init; }
        public required Func<string, Task<bool>> IsMainConfirmedPresentAsync { get; init; }
        public required Func<string, Task<bool>> TryDeleteTempWithReconnectAsync { get; init; }
        public Func<string, bool, CancellationToken, Task<RemoteFileExistence>>? CheckArchiveTargetExistsAsync { get; init; }
        public Func<string, CancellationToken, Task<bool>>? EnsureRemoteDirectoryAsync { get; init; }
    }

    /// <summary>
    /// P1-01 / P2-01 (v1.2.6): 公開直後に期待サイズより短い通常ファイル (0 &lt; publishedSize &lt; expectedLocalSize) を検知した際、
    /// それが「今回の送信ファイルが短縮されたもの」か「別担当者が保存した別の短いファイル D」かをバイト単位で厳密判別する。
    /// ・true: 送信元ローカルファイルの先頭 publishedSize バイトと完全一致（今回の送信物の短縮と確定）。
    /// ・false: 内容不一致（別担当者のファイル D であり、絶対に改名・削除してはならない）。
    /// ・null: 0 バイトまたは取得不能により判別不能（安全側として改名・削除せず保護する）。
    /// </summary>
    internal static async Task<bool?> VerifyRemoteFileMatchesLocalPrefixAsync(
        IRemoteStorageClient client,
        string remotePath,
        string localSourcePath,
        long publishedSize,
        CancellationToken ct)
    {
        // 0 バイトは空ファイル更新 D と区別できないため安全側 (null) で保護する
        if (publishedSize <= 0) return null;
        string probePath = Path.Combine(Path.GetTempPath(), $"ftpdx_pubcheck_{Guid.NewGuid():N}.tmp");
        try
        {
            var st = await client.DownloadFileAsync(probePath, remotePath, null, ct);
            if (st != FtpStatus.Success || !File.Exists(probePath)) return null;
            var fi = new FileInfo(probePath);
            if (fi.Length != publishedSize) return null;

            using var remFs = new FileStream(probePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var locFs = new FileStream(localSourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (locFs.Length < publishedSize) return false;

            byte[] remBuf = new byte[8192];
            byte[] locBuf = new byte[8192];
            long remaining = publishedSize;
            while (remaining > 0)
            {
                int toRead = (int)Math.Min(remBuf.Length, remaining);
                int rRead = await remFs.ReadAsync(remBuf.AsMemory(0, toRead), ct);
                if (rRead <= 0) return null;
                int lTotal = 0;
                while (lTotal < rRead)
                {
                    int lRead = await locFs.ReadAsync(locBuf.AsMemory(lTotal, rRead - lTotal), ct);
                    if (lRead <= 0) return false;
                    lTotal += lRead;
                }
                if (!remBuf.AsSpan(0, rRead).SequenceEqual(locBuf.AsSpan(0, rRead)))
                {
                    return false;
                }
                remaining -= rRead;
            }
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
        finally
        {
            TryDeleteFile(probePath);
        }
    }

    private static Task<SafeUploadOutcome> UploadFileAtomicSafeAsync(
        IRemoteStorageClient client,
        FtpConnectionInfo connInfo,
        FtpProfile? cachedProfile,
        FtpEncryptionMode? lockedEnc,
        string activeSessionId,
        string localPath,
        string remotePath,
        long expectedLocalSize,
        IProgress<FtpProgress>? progress,
        Func<IRemoteStorageClient, CancellationToken, Task<RemoteFileExistence>>? beforeCommitSwapAsync,
        Action<string> log,
        CancellationToken ct,
        Action? onMainConfirmedNotFound = null,
        Func<IRemoteStorageClient, long, CancellationToken, Task<(RemoteFileExistence Existence, long VerifiedSize)>>? ensureBackupMatchesSizeBeforeStagingAsync = null,
        RemoteOldFileArchiveConfig? remoteArchiveConfig = null,
        ConcurrentDictionary<string, byte>? reservedArchiveRemotePaths = null,
        RemoteArchiveBatchContext? remoteArchiveBatchContext = null,
        Func<IRemoteStorageClient, string, long, CancellationToken, Task>? backupStagedOldBeforeFinalSwapAsync = null,
        Func<bool>? verifyLocalBackupStillIntactBeforeSwap = null,
        Func<IRemoteStorageClient, CancellationToken, Task<bool>>? verifyApprovedExistingVersionStillMatchesAsync = null,
        Func<(LocalBackupRequirement Requirement, string BackupLocalPath, string Sha256, long Size)>? getCurrentLocalBackupMetadata = null,
        Func<(string SnapshotDir, string ManifestPath)>? getCurrentLocalBackupSnapshotLocation = null,
        UploadBatchOptimizationContext? uploadBatchOptCtx = null,
        bool preConfirmedNotFound = false)
    {
        int pSlash = remotePath.LastIndexOf('/');
        string uploadParentDir = pSlash > 0 ? remotePath[..pSlash] : "/";
        var ops = new SafeUploadRemoteOps
        {
            GetCurrentLocalBackupMetadata = getCurrentLocalBackupMetadata,
            GetCurrentLocalBackupSnapshotLocation = getCurrentLocalBackupSnapshotLocation,
            PreferTwoStageOverwriteStaging = !connInfo.Encryption.IsS3(),
            VerifyApprovedExistingVersionStillMatchesAsync = verifyApprovedExistingVersionStillMatchesAsync == null
                ? null
                : tok => verifyApprovedExistingVersionStillMatchesAsync(client, tok),
            VerifyPublishedMatchesLocalPrefixAsync = (rem, loc, pubSz, tok) =>
                VerifyRemoteFileMatchesLocalPrefixAsync(client, rem, loc, pubSz, tok),
            ConfirmBeforeSwapWithExistenceAsync = beforeCommitSwapAsync == null
                ? null
                : tok => beforeCommitSwapAsync(client, tok),
            OnMainConfirmedNotFound = onMainConfirmedNotFound,
            EnsureBackupMatchesSizeBeforeStagingAsync = ensureBackupMatchesSizeBeforeStagingAsync == null
                ? null
                : (liveSize, tok) => ensureBackupMatchesSizeBeforeStagingAsync(client, liveSize, tok),
            BackupStagedOldBeforeFinalSwapAsync = backupStagedOldBeforeFinalSwapAsync == null
                ? null
                : (stagedOldPath, liveSize, tok) => backupStagedOldBeforeFinalSwapAsync(client, stagedOldPath, liveSize, tok),
            VerifyLocalBackupStillIntactBeforeSwap = verifyLocalBackupStillIntactBeforeSwap,
            VerifyPublishedMainSizeAsync = (rem, tok) => TryGetVerifiedRemoteFileSizeAsync(client, rem, tok),
            GetInitialOriginalSizeAsync = async (rem, tok) =>
            {
                if (preConfirmedNotFound) return -1L;
                try { return await client.GetFileSizeAsync(rem, tok); } catch { return -1; }
            },
            UploadTempAsync = async (loc, tmpRem, tok) =>
            {
                bool dirAlreadyEnsured = uploadBatchOptCtx != null && uploadBatchOptCtx.IsDirectoryEnsured(uploadParentDir);
                if (dirAlreadyEnsured)
                {
                    uploadBatchOptCtx!.RecordSkippedCreateDirCall();
                    try
                    {
                        var st = await client.UploadFileAsync(loc, tmpRem, createRemoteDir: false, progress, tok);
                        if (st == FtpStatus.Success) return st;
                    }
                    catch (OperationCanceledException) when (tok.IsCancellationRequested) { throw; }
                    catch { uploadBatchOptCtx.InvalidateDirectory(uploadParentDir); }
                }
                var fallbackSt = await client.UploadFileAsync(loc, tmpRem, createRemoteDir: true, progress, tok);
                if (fallbackSt == FtpStatus.Success) uploadBatchOptCtx?.MarkDirectoryEnsured(uploadParentDir, createdByBatch: false);
                return fallbackSt;
            },
            VerifyUploadedTempSizeAsync = (remDir, tmpRem, tok) => VerifyUploadedTempFileSizeAsync(client, remDir, tmpRem, tok),
            RenameAsync = (src, dst, tok) => client.RenameAsync(src, dst, tok, isDirectory: false),
            VerifyDirectSwapOutcomeAsync = (tmpRem, rem, expSz) =>
                VerifyDirectSwapOutcomeAsync(client, connInfo, cachedProfile, lockedEnc, tmpRem, rem, expSz),
            EnsureConnectedAsync = async tok =>
            {
                if (!client.IsConnected)
                {
                    await ConnectClientAsync(client, connInfo, cachedProfile, tok, lockedEnc);
                }
            },
            CheckMainExistsAsync = (rem, tok) => CheckRemoteFileExistsThreeStateAsync(client, rem, tok),
            CheckTempExistsAsync = (tmpRem, tok) => CheckRemoteFileExistsThreeStateAsync(client, tmpRem, tok, isManagedInternalTempFile: true),
            GetVerifiedRemoteSizeAsync = (rem, tok) => TryGetVerifiedRemoteFileSizeAsync(client, rem, tok),
            ConfirmOldStagedAsync = (rem, oldRem) => ConfirmOldStagedViaFreshConnectionAsync(connInfo, cachedProfile, lockedEnc, rem, oldRem),
            DeleteOldAndVerifyGoneAsync = async (oldRem, tok) =>
            {
                try
                {
                    // P2-05 / P2-02 (v1.2.5): 旧退避ファイル清掃の存在確認直後・DeleteFile 実行直前にも
                    // ローカル退避ファイルの整合を検証し、待機中の消失・改変時は削除せず保護する。
                    return await TryDeleteManagedFileStrictCoreAsync(
                        (path, isInternal, t) => CheckRemoteFileExistsThreeStateAsync(client, path, t, isManagedInternalTempFile: isInternal),
                        (path, t) => client.DeleteFileAsync(path, t),
                        oldRem,
                        tok,
                        verifyPreDeleteCondition: verifyLocalBackupStillIntactBeforeSwap);
                }
                catch (PreDeleteBackupGuardFailedException)
                {
                    throw;
                }
                catch { return false; }
            },
            TryRollbackOldAsync = (oldRem, rem, origSz) =>
                TryRollbackStagedOldFileAsync(client, connInfo, cachedProfile, lockedEnc, oldRem, rem, origSz, log),
            IsMainConfirmedPresentAsync = rem => IsMainFileConfirmedPresentAsync(client, connInfo, cachedProfile, lockedEnc, rem),
            TryDeleteTempWithReconnectAsync = tmpRem => TryDeleteTempRemoteWithReconnectAsync(client, connInfo, cachedProfile, lockedEnc, tmpRem),
            CheckArchiveTargetExistsAsync = (archRem, isManagedTrashPath, tok) =>
                CheckRemoteFileExistsThreeStateAsync(client, archRem, tok, isManagedInternalTempFile: isManagedTrashPath),
            EnsureRemoteDirectoryAsync = async (archDir, tok) =>
            {
                string exactDir = ValidateExactRemotePath(archDir);
                if (exactDir == "/") return false;
                bool existedBefore = false;
                try { existedBefore = await client.DirectoryExistsAsync(exactDir, tok); } catch { }
                if (existedBefore) return false;

                bool created = await client.CreateDirectoryAsync(exactDir, force: true, tok);
                if (created) return true;
                if (await client.DirectoryExistsAsync(exactDir, tok)) return false;
                throw new IOException($"サーバー上の退避フォルダを作成できませんでした（権限不足または同名ファイル衝突の可能性があります）: {exactDir}");
            }
        };

        return ExecuteSafeUploadCoreAsync(
            connInfo, activeSessionId, localPath, remotePath, expectedLocalSize, ops, beforeCommitSwapAsync: null, log, ct,
            remoteArchiveConfig, reservedArchiveRemotePaths, remoteArchiveBatchContext);
    }

    /// <summary>
    /// P1-01 / P2-03 (v0.8.2):
    /// 1) MoveToTrashDir 時はバッチ共有コンテキスト(remoteArchiveBatchContext)を通じて退避親フォルダを作成・検証し、
    ///    「このバッチが新規作成した空フォルダ」か「バッチ開始前から既存だったフォルダ」かを全ワーカー間で一貫共有する。
    /// 2) 候補探索時はまず排他予約のみ(SecondaryRemotePath)をクロスプロセス Mutex 内で確保し、
    ///    サーバー上の不存在(NotFound)を確認できた後にのみ、復旧対象(OldRemotePath + OldStagedPending)へ原子昇格する。
    ///    これにより予約途中の強制終了でも未確認候補が誤復元されることを構造的に防止する。
    /// </summary>
    internal static async Task<string> ResolveUniqueRemoteArchiveDestinationAsync(
        UploadJournalEntry journal,
        string remotePath,
        RemoteOldFileArchiveConfig config,
        string timestampTag,
        long liveOriginalSize,
        SafeUploadRemoteOps ops,
        ConcurrentDictionary<string, byte>? reservedArchiveRemotePaths,
        CancellationToken ct,
        RemoteArchiveBatchContext? remoteArchiveBatchContext = null,
        FtpConnectionInfo? connInfo = null)
    {
        bool isTrashMode = config.Mode == RemoteOldFileArchiveMode.MoveToTrashDir;
        bool parentDirCreatedByBatch = false;
        var effectiveReserved = reservedArchiveRemotePaths ?? remoteArchiveBatchContext?.ReservedArchiveRemotePaths;

        if (isTrashMode && ops.EnsureRemoteDirectoryAsync != null)
        {
            string firstCandidate = BuildRemoteArchiveCandidatePath(remotePath, config, timestampTag, attempt: 1);
            int slashIdx = firstCandidate.LastIndexOf('/');
            string parentDir = slashIdx > 0 ? firstCandidate[..slashIdx] : "/";
            if (parentDir != "/")
            {
                try
                {
                    parentDirCreatedByBatch = remoteArchiveBatchContext != null
                        ? await remoteArchiveBatchContext.EnsureDirectoryAndCheckCreatedByBatchAsync(parentDir, ops.EnsureRemoteDirectoryAsync, ct)
                        : await ops.EnsureRemoteDirectoryAsync(parentDir, ct);
                }
                catch (OperationCanceledException) { throw; }
                catch (NonRetryableTransferException) { throw; }
                catch (Exception dirEx)
                {
                    throw new NonRetryableTransferException(
                        SafeUploadOutcome.RecoveryRequired,
                        $"サーバー上の退避フォルダ ({parentDir}) を準備できなかったため上書きを安全中止しました（権限不足・非対応サーバーの場合は「同フォルダに改名 (.bak)」をご検討ください）: {dirEx.Message}",
                        dirEx);
                }
            }
        }

        bool trustEmptyNewTrashDir = isTrashMode && parentDirCreatedByBatch;

        for (int attempt = 1; attempt <= 100; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            string candidate = BuildRemoteArchiveCandidatePath(remotePath, config, timestampTag, attempt);

            if (effectiveReserved != null && !effectiveReserved.TryAdd(candidate, 1))
            {
                continue;
            }

            string canonicalCandidate = connInfo != null ? ToCanonicalRemotePath(connInfo, candidate) : candidate;
            bool reservedInJournal = false;
            try
            {
                if (!UploadRecoveryJournal.TryReserveArchiveCandidatePathStrict(journal, canonicalCandidate))
                {
                    effectiveReserved?.TryRemove(candidate, out _);
                    continue;
                }
                reservedInJournal = true;

                var exState = ops.CheckArchiveTargetExistsAsync != null
                    ? await ops.CheckArchiveTargetExistsAsync(candidate, trustEmptyNewTrashDir, ct)
                    : await ops.CheckMainExistsAsync(candidate, ct);

                if (exState == RemoteFileExistence.NotFound)
                {
                    if (UploadRecoveryJournal.TryCommitReservedOldRemotePathStrict(journal, canonicalCandidate, liveOriginalSize))
                    {
                        return candidate;
                    }
                    UploadRecoveryJournal.ClearReservedArchiveCandidatePathStrict(journal);
                    effectiveReserved?.TryRemove(candidate, out _);
                    continue;
                }

                if (exState == RemoteFileExistence.Unknown)
                {
                    UploadRecoveryJournal.ClearReservedArchiveCandidatePathStrict(journal);
                    effectiveReserved?.TryRemove(candidate, out _);
                    throw new NonRetryableTransferException(
                        SafeUploadOutcome.CommitStateUnknown,
                        $"サーバー側旧ファイル保存先の存在状態を確認できないため上書きを安全停止しました: {candidate}");
                }

                // Exists / DirectoryConflict -> 未確定予約を解放して次の連番候補を試行
                UploadRecoveryJournal.ClearReservedArchiveCandidatePathStrict(journal);
                effectiveReserved?.TryRemove(candidate, out _);
            }
            catch
            {
                if (reservedInJournal)
                {
                    try { UploadRecoveryJournal.ClearReservedArchiveCandidatePathStrict(journal); } catch { }
                }
                effectiveReserved?.TryRemove(candidate, out _);
                throw;
            }
        }

        throw new NonRetryableTransferException(
            SafeUploadOutcome.RecoveryRequired,
            $"サーバー側旧ファイル保存先の衝突しないファイル名を確保できませんでした: {remotePath}");
    }

    internal static async Task<SafeUploadOutcome> ExecuteSafeUploadCoreAsync(
        FtpConnectionInfo connInfo,
        string activeSessionId,
        string localPath,
        string remotePath,
        long expectedLocalSize,
        SafeUploadRemoteOps ops,
        Func<CancellationToken, Task>? beforeCommitSwapAsync,
        Action<string> log,
        CancellationToken ct,
        RemoteOldFileArchiveConfig? remoteArchiveConfig = null,
        ConcurrentDictionary<string, byte>? reservedArchiveRemotePaths = null,
        RemoteArchiveBatchContext? remoteArchiveBatchContext = null)
    {
        int lastSlash = remotePath.LastIndexOf('/');
        string remoteDir = lastSlash > 0 ? remotePath[..lastSlash] : "/";
        string dirPrefix = remoteDir == "/" ? "" : remoteDir;
        bool preserveOldOnServer = remoteArchiveConfig is { Enabled: true };
        string archiveTimestampTag = !string.IsNullOrWhiteSpace(remoteArchiveConfig?.BatchTimestampTag)
            ? remoteArchiveConfig!.BatchTimestampTag!
            : BuildRemoteArchiveBatchTag();
        if (preserveOldOnServer && remoteArchiveConfig!.Mode == RemoteOldFileArchiveMode.MoveToTrashDir)
        {
            string normTrash = ValidateAndNormalizeRemoteArchiveTrashDir(remoteArchiveConfig.TrashDirectory);
            if (IsRemotePathUnderDirectory(remotePath, normTrash) || IsRemotePathUnderDirectory(normTrash, remotePath))
            {
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"アップロード先 ({remotePath}) がサーバー退避フォルダ ({normTrash}) と重複または親子衝突するため、循環退避を防ぐ目的でアップロードを中止しました。");
            }
        }
        string tempRemote = BuildIndependentRemoteTempPath(dirPrefix, ".ftpdxtmp");
        string initialInternalOldRemote = BuildIndependentRemoteTempPath(dirPrefix, ".ftpdxold");
        string oldRemote = initialInternalOldRemote;

        string siteKey = BuildSiteKey(connInfo);
        string resourceKey = BuildResourceKey(connInfo);

        string canonicalMainRemote = ToCanonicalRemotePath(connInfo, remotePath);
        string canonicalTempRemote = ToCanonicalRemotePath(connInfo, tempRemote);
        string canonicalInitialOldRemote = ToCanonicalRemotePath(connInfo, initialInternalOldRemote);

        var journal = new UploadJournalEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            ResourceKey = resourceKey,
            SiteKey = siteKey,
            Host = connInfo.Host,
            Port = connInfo.Port,
            User = connInfo.User,
            RemotePath = canonicalMainRemote,
            TempRemotePath = canonicalTempRemote,
            OldRemotePath = canonicalInitialOldRemote,
            ExpectedNewSize = expectedLocalSize,
            OwnerSessionId = activeSessionId,
            State = UploadJournalState.TempUploadPending
        };

        void SyncLocalBackupMetadataToJournal(bool existingFileStaged = false)
        {
            if (ops.GetCurrentLocalBackupMetadata != null)
            {
                var (req, bkPath, bkSha, bkSz) = ops.GetCurrentLocalBackupMetadata();
                // P2-01 (v1.2.8): バックアップ有効でも新規アップロード（既存ファイル未退避かつ既存スナップショットなし）は
                // NotRequired のまま保持し、既存ファイルを退避 (existingFileStaged == true) した場合のみ Required へ昇格する。
                journal.LocalBackupRequirement = (existingFileStaged && ops.BackupStagedOldBeforeFinalSwapAsync != null)
                    ? LocalBackupRequirement.Required
                    : req;
                journal.LocalBackupPath = bkPath ?? "";
                journal.LocalBackupSha256 = bkSha ?? "";
                journal.LocalBackupSize = bkSz;
                if (journal.LocalBackupRequirement == LocalBackupRequirement.Required && ops.GetCurrentLocalBackupSnapshotLocation != null)
                {
                    var (snapDir, manPath) = ops.GetCurrentLocalBackupSnapshotLocation();
                    journal.LocalBackupSnapshotDir = snapDir ?? "";
                    journal.LocalBackupManifestPath = manPath ?? "";
                }
                else if (journal.LocalBackupRequirement == LocalBackupRequirement.NotRequired)
                {
                    journal.LocalBackupSnapshotDir = "";
                    journal.LocalBackupManifestPath = "";
                }
            }
            else if (existingFileStaged && ops.BackupStagedOldBeforeFinalSwapAsync != null)
            {
                journal.LocalBackupRequirement = LocalBackupRequirement.Required;
                if (ops.GetCurrentLocalBackupSnapshotLocation != null)
                {
                    var (snapDir, manPath) = ops.GetCurrentLocalBackupSnapshotLocation();
                    journal.LocalBackupSnapshotDir = snapDir ?? "";
                    journal.LocalBackupManifestPath = manPath ?? "";
                }
            }
            else
            {
                journal.LocalBackupRequirement = LocalBackupRequirement.NotRequired;
                journal.LocalBackupSnapshotDir = "";
                journal.LocalBackupManifestPath = "";
            }
        }

        SyncLocalBackupMetadataToJournal(existingFileStaged: false);
        UploadRecoveryJournal.RegisterNewStrict(journal);
        bool needsTempCleanup = true;
        bool journalRemoved = false;
        bool explicitUserAbort = false;
        bool tempUploadTransferReturnedSuccess = false;
        bool tempConfirmedIncomplete = false;

        try
        {
            long origSz = await ops.GetInitialOriginalSizeAsync(remotePath, ct);
            if (origSz >= 0) journal.OriginalSize = origSz;

            var status = await ops.UploadTempAsync(localPath, tempRemote, ct);
            if (status != FtpStatus.Success)
            {
                throw new IOException($"一時ファイルへのアップロードに失敗しました ({status})");
            }
            tempUploadTransferReturnedSuccess = true;

            if (expectedLocalSize >= 0)
            {
                long uploadedSize = await ops.VerifyUploadedTempSizeAsync(remoteDir, tempRemote, ct);
                if (uploadedSize < 0)
                {
                    throw new IOException($"アップロード後の一時ファイルサイズを確認できませんでした（安全のため切替中止）: {tempRemote}");
                }
                if (uploadedSize != expectedLocalSize)
                {
                    tempConfirmedIncomplete = true;
                    throw new IOException($"アップロード後のサイズ不一致を検知しました (ローカル: {expectedLocalSize} / サーバー: {uploadedSize})");
                }
            }

            journal.State = UploadJournalState.TempUploaded;
            UploadRecoveryJournal.UpsertStrict(journal);

            // P1-01: 承認・バックアップ確認時点の MAIN 存在状態と、最終存在確認(CheckMainExistsAsync)の結果を連動検証する共通ヘルパー
            async Task<RemoteFileExistence> RunPreSwapApprovalAndVerifyMainAsync(string phaseLabel)
            {
                RemoteFileExistence approvedMainExistence = RemoteFileExistence.NotFound;
                for (int pass = 0; pass < 2; pass++)
                {
                    if (ops.ConfirmBeforeSwapWithExistenceAsync != null)
                    {
                        try
                        {
                            approvedMainExistence = await ops.ConfirmBeforeSwapWithExistenceAsync(ct);
                        }
                        catch (Exception preEx) when (preEx is OperationCanceledException or UploadSkippedByUserException)
                        {
                            explicitUserAbort = true;
                            throw;
                        }
                    }
                    else if (beforeCommitSwapAsync != null)
                    {
                        try
                        {
                            await beforeCommitSwapAsync(ct);
                        }
                        catch (Exception preEx) when (preEx is OperationCanceledException or UploadSkippedByUserException)
                        {
                            explicitUserAbort = true;
                            throw;
                        }
                    }

                    var liveMainEx = await ops.CheckMainExistsAsync(remotePath, ct);
                    if (liveMainEx == RemoteFileExistence.DirectoryConflict)
                    {
                        explicitUserAbort = true;
                        throw new NonRetryableTransferException(
                            SafeUploadOutcome.RecoveryRequired,
                            $"{phaseLabel}直前の確認でアップロード先に同名のディレクトリを検出したため中止しました: {remotePath}");
                    }
                    if (liveMainEx == RemoteFileExistence.Unknown)
                    {
                        journal.State = UploadJournalState.CommitStateUnknown;
                        journal.Note = $"{phaseLabel}直前のリモート対象状態を確認できなかったため安全停止しました（シンボリックリンク・応答不明等）。";
                        UploadRecoveryJournal.UpsertStrict(journal);
                        throw new NonRetryableTransferException(
                            SafeUploadOutcome.CommitStateUnknown,
                            $"{phaseLabel}直前のリモート対象状態を確認できないため自動再試行を停止しました: {remotePath}");
                    }

                    // P1-01: 最終存在確認で NotFound を検出した場合も、以前取得していた個別上書き承認を確実に無効化する
                    if (liveMainEx == RemoteFileExistence.NotFound)
                    {
                        ops.OnMainConfirmedNotFound?.Invoke();
                    }

                    // P1-01: 承認時は NotFound だったのに最終確認で Exists が出現した場合、上書き承認＆バックアップを再実行する
                    if (ops.ConfirmBeforeSwapWithExistenceAsync != null &&
                        approvedMainExistence == RemoteFileExistence.NotFound &&
                        liveMainEx == RemoteFileExistence.Exists)
                    {
                        if (pass == 0)
                        {
                            continue;
                        }
                        explicitUserAbort = true;
                        throw new NonRetryableTransferException(
                            SafeUploadOutcome.RecoveryRequired,
                            $"{phaseLabel}直前に未承認の既存ファイルが出現したため上書きを中止しました: {remotePath}");
                    }

                    // P1-02 (v1.2.6): 既存ファイルの承認後に、最終確認の応答前までに別版へ更新されていないかを検証する
                    if (liveMainEx == RemoteFileExistence.Exists &&
                        ops.VerifyApprovedExistingVersionStillMatchesAsync != null)
                    {
                        bool versionStillApproved = await ops.VerifyApprovedExistingVersionStillMatchesAsync(ct);
                        if (!versionStillApproved)
                        {
                            ops.OnMainConfirmedNotFound?.Invoke();
                            if (pass == 0)
                            {
                                continue;
                            }
                            explicitUserAbort = true;
                            throw new NonRetryableTransferException(
                                SafeUploadOutcome.RecoveryRequired,
                                $"{phaseLabel}直前にリモートファイルが別版へ更新されたため上書きを中止しました: {remotePath}");
                        }
                    }

                    return liveMainEx;
                }

                explicitUserAbort = true;
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"{phaseLabel}直前の既存ファイル承認状態を確定できなかったため上書きを中止しました: {remotePath}");
            }

            // P2-06 / P2-04: 切替直前の一時ファイル種別・存在・サイズ検証ヘルパー。
            // MAIN退避後(allowRollbackOnFailure=true)に異常を検出した場合は TempIntegrityBeforeFinalSwapException を投げ、
            // 既存の安全ロールバック処理(old -> main)へ確実に接続する。
            async Task EnsureTempReadyBeforeSwapAsync(string phaseLabel, bool allowRollbackOnFailure = false)
            {
                if (ops.CheckTempExistsAsync != null)
                {
                    var tempEx = await ops.CheckTempExistsAsync(tempRemote, ct);
                    if (tempEx != RemoteFileExistence.Exists)
                    {
                        string msg = $"{phaseLabel}直前の一時ファイルが通常ファイルではないため切替を中止しました (状態={tempEx}): {tempRemote}";
                        if (allowRollbackOnFailure)
                        {
                            throw new TempIntegrityBeforeFinalSwapException(msg);
                        }
                        journal.State = UploadJournalState.CommitStateUnknown;
                        journal.Note = msg;
                        UploadRecoveryJournal.UpsertStrict(journal);
                        throw new NonRetryableTransferException(SafeUploadOutcome.CommitStateUnknown, msg);
                    }
                }
                if (expectedLocalSize >= 0)
                {
                    long liveTempSz = await ops.VerifyUploadedTempSizeAsync(remoteDir, tempRemote, ct);
                    if (liveTempSz != expectedLocalSize)
                    {
                        string msg = $"{phaseLabel}直前の一時ファイルサイズ不一致または確認不能のため切替を中止しました (期待={expectedLocalSize} / 実測={liveTempSz}): {tempRemote}";
                        if (allowRollbackOnFailure)
                        {
                            throw new TempIntegrityBeforeFinalSwapException(msg);
                        }
                        journal.State = UploadJournalState.CommitStateUnknown;
                        journal.Note = msg;
                        UploadRecoveryJournal.UpsertStrict(journal);
                        throw new NonRetryableTransferException(SafeUploadOutcome.CommitStateUnknown, msg);
                    }
                }
            }

            // P1-01 (v1.2.5): 一時ファイル検証を先に完了してから本体の存在確認・上書き承認を行うことで、
            // サイズ照会中に他担当者が作成した同名ファイル D を無確認・無退避で直接上書きする窓を排除する。
            await EnsureTempReadyBeforeSwapAsync("直接リネーム", allowRollbackOnFailure: false);
            var preDirectMainEx = await RunPreSwapApprovalAndVerifyMainAsync("直接リネーム");

            // P2-02 (v1.2.6): 既存ファイルの上書き時は PreferTwoStageOverwriteStaging により 2 段階退避 (MAIN->OLD) を優先し、
            // 公開直前の短縮異常等でも旧版が失われず自動ロールバックできるようにする。
            bool skipDirectSwapToArchiveOld =
                (preserveOldOnServer || ops.BackupStagedOldBeforeFinalSwapAsync != null || ops.PreferTwoStageOverwriteStaging) &&
                preDirectMainEx == RemoteFileExistence.Exists;
            bool directRenameSucceeded = false;
            bool directSwapTempCleanupPending = false;
            long directCopyVerifiedSize = -1;

            if (!skipDirectSwapToArchiveOld)
            {
                journal.State = UploadJournalState.DirectSwapPending;
                UploadRecoveryJournal.UpsertStrict(journal);

                try
                {
                    await ops.RenameAsync(tempRemote, remotePath, ct);
                    directRenameSucceeded = true;
                    needsTempCleanup = false;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (RemoteRenameCopySucceededDeleteFailedException copyDelEx)
                {
                    // P2-03 (v1.2.6): コピー後の移動元削除失敗時でも、公開先のサイズが予定サイズと一致するか必ず検証する
                    log($"[切替済み・一時ファイル清掃] {remotePath}: {copyDelEx.Message}");
                    directCopyVerifiedSize = copyDelEx.VerifiedDestinationSize;
                    bool cleaned = await ops.TryDeleteTempWithReconnectAsync(tempRemote);
                    needsTempCleanup = false;
                    directSwapTempCleanupPending = !cleaned;
                    directRenameSucceeded = true;
                }
                catch (Exception directEx)
                {
                    var (confirmedSuccess, confirmedStillTemp) = await ops.VerifyDirectSwapOutcomeAsync(tempRemote, remotePath, expectedLocalSize);

                    if (confirmedSuccess)
                    {
                        directRenameSucceeded = true;
                        needsTempCleanup = false;
                    }
                    else if (!confirmedStillTemp)
                    {
                        journal.State = UploadJournalState.CommitStateUnknown;
                        journal.Note = $"直接リネーム後の状態を確認できませんでした: {directEx.Message}";
                        UploadRecoveryJournal.UpsertStrict(journal);
                        throw new NonRetryableTransferException(
                            SafeUploadOutcome.CommitStateUnknown,
                            $"直接リネーム後のリモート状態を確認できないため自動再試行を停止しました: {remotePath}",
                            directEx);
                    }
                    else
                    {
                        // P2-08: 直接リネームが未実行で一時ファイルが確実に残存していることが確定したため、
                        // 状態を TempUploaded へ戻して永続記録する（後続の再確認でスキップ・キャンセル時に確実に清掃・ロック解除可能にする）
                        journal.State = UploadJournalState.TempUploaded;
                        UploadRecoveryJournal.UpsertStrict(journal);
                    }
                }
            }

            if (directRenameSucceeded)
            {
                // P2-06 (v1.2.6) / P2-01 (v1.2.8): 新規アップロードの直接切替では退避すべき旧版が存在しないため NotRequired を確定してから Swapped を記録する
                if (preDirectMainEx == RemoteFileExistence.NotFound)
                {
                    journal.LocalBackupRequirement = LocalBackupRequirement.NotRequired;
                    journal.LocalBackupPath = "";
                    journal.LocalBackupSha256 = "";
                    journal.LocalBackupSize = -1;
                    journal.LocalBackupSnapshotDir = "";
                    journal.LocalBackupManifestPath = "";
                }
                else
                {
                    SyncLocalBackupMetadataToJournal(existingFileStaged: false);
                }
                journal.State = UploadJournalState.Swapped;
                UploadRecoveryJournal.UpsertStrict(journal);

                if (expectedLocalSize >= 0)
                {
                    long directPublishedSz = directCopyVerifiedSize;
                    if (directPublishedSz < 0 && ops.VerifyPublishedMainSizeAsync != null)
                    {
                        try
                        {
                            directPublishedSz = await ops.VerifyPublishedMainSizeAsync(remotePath, ct);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            // P2-06 (v1.2.6): 公開済みの確認中にキャンセルされたため「未完了」ではなく「公開切替済み・確認中断」を明示通知
                            string cancelNote = $"ファイル ({remotePath}) はサーバーへ公開切替済みですが、公開後のサイズ確認中にキャンセルされました（サーバー側には反映済みの可能性があります）。再送信前にサーバー上の内容および「コマンド → 復旧保留の確認・解決...」を確認してください。";
                            journal.Note = cancelNote;
                            UploadRecoveryJournal.UpsertStrict(journal);
                            log($"[公開後確認中断] {cancelNote}");
                            throw new NonRetryableTransferException(SafeUploadOutcome.CommitStateUnknown, cancelNote);
                        }
                    }

                    if (directPublishedSz >= 0 && directPublishedSz != expectedLocalSize)
                    {
                        // P2-02 / P2-03 (v1.2.6): 実際に短縮された自ファイル (0 < sz < expected && prefix一致) のみ撤去し、
                        // 他担当者の別ファイル D (sz > expected または内容不一致) は絶対に消さず保護する。
                        bool? isOwnTruncatedPrefix = null;
                        if (directPublishedSz > 0 && directPublishedSz < expectedLocalSize)
                        {
                            isOwnTruncatedPrefix = ops.VerifyPublishedMatchesLocalPrefixAsync != null
                                ? await ops.VerifyPublishedMatchesLocalPrefixAsync(remotePath, localPath, directPublishedSz, CancellationToken.None)
                                : true;
                        }

                        if (isOwnTruncatedPrefix == true && preDirectMainEx == RemoteFileExistence.NotFound)
                        {
                            bool removedTruncated = false;
                            try
                            {
                                await ops.RenameAsync(remotePath, tempRemote, CancellationToken.None);
                                needsTempCleanup = true;
                                removedTruncated = await ops.TryDeleteTempWithReconnectAsync(tempRemote);
                                if (removedTruncated) needsTempCleanup = false;
                            }
                            catch { }

                            if (removedTruncated)
                            {
                                UploadRecoveryJournal.RemoveStrict(journal.Id);
                                journalRemoved = true;
                                string cleanMsg = $"新規公開直後に不完全なファイルサイズを検知したため公開先から撤去しました (期待={expectedLocalSize} B / 実測={directPublishedSz} B / 元の既存ファイルなし): {remotePath}";
                                log($"[新規公開後サイズ不一致・撤去完了] {cleanMsg}");
                                throw new NonRetryableTransferException(SafeUploadOutcome.CommitStateUnknown, cleanMsg);
                            }
                        }

                        string priorInfo = preDirectMainEx == RemoteFileExistence.NotFound
                            ? "（元の既存ファイルは存在しませんでした）"
                            : "（直接切替のためサーバー上に旧版は残っていません）";
                        string msg = $"直接切替後の公開ファイルサイズ不一致を検知しました (期待={expectedLocalSize} B / 実測={directPublishedSz} B){priorInfo}: {remotePath}";
                        journal.State = UploadJournalState.ManualReviewRequired;
                        journal.Note = msg;
                        UploadRecoveryJournal.UpsertStrict(journal);
                        throw new NonRetryableTransferException(SafeUploadOutcome.CommitStateUnknown, msg);
                    }
                    else if (directPublishedSz < 0 && ops.VerifyPublishedMainSizeAsync != null)
                    {
                        // P2-01 (v1.2.6): 公開後のサイズ照会自体が失敗・種別不明 (-1 / -2) の場合はファイルを改名・削除せず確認待ちとして保護する
                        string msg = $"直接切替は実行されましたが、公開後のファイルサイズ／種別を確認できませんでした (状態コード={directPublishedSz}): {remotePath}";
                        journal.State = UploadJournalState.ManualReviewRequired;
                        journal.Note = msg;
                        UploadRecoveryJournal.UpsertStrict(journal);
                        throw new NonRetryableTransferException(SafeUploadOutcome.CommitStateUnknown, msg);
                    }
                }

                if (directSwapTempCleanupPending)
                {
                    journal.State = UploadJournalState.TempPendingCleanup;
                    journal.Note = "コピーによる切替と公開サイズ検証は完了しましたが、一時ファイル削除を次回接続時へ保留しました。";
                    UploadRecoveryJournal.UpsertStrict(journal);
                    return SafeUploadOutcome.Completed;
                }

                UploadRecoveryJournal.RemoveStrict(journal.Id);
                journalRemoved = true;
                return SafeUploadOutcome.Completed;
            }

            // 2) 直接置換不可サーバーまたはサーバー側旧ファイル自動保存向け: 旧ファイル退避方式へ移行
            RemoteFileExistence existsNow;
            if (skipDirectSwapToArchiveOld)
            {
                existsNow = RemoteFileExistence.Exists;
            }
            else
            {
                await ops.EnsureConnectedAsync(ct);
                existsNow = await RunPreSwapApprovalAndVerifyMainAsync("旧ファイル退避切替");
                await EnsureTempReadyBeforeSwapAsync("旧ファイル退避切替", allowRollbackOnFailure: false);
            }

            // P1-01 (v0.8.2): サーバー側旧ファイル保存が有効な場合は、未確認の候補パスを復旧対象として扱わないよう、
            // 候補の不存在確認と復旧対象確定(TryCommitReservedOldRemotePathStrict)が完了するまで TempUploaded のまま維持する。
            if (!preserveOldOnServer)
            {
                journal.State = UploadJournalState.OldStagedPending;
                UploadRecoveryJournal.UpsertStrict(journal);
            }

            bool stagedOldConfirmed = false;
            try
            {
                if (existsNow == RemoteFileExistence.Exists)
                {
                    // P1-02: 退避直前の種類確認失敗(-2)を絶対に無視してリネームしない。
                    // -2 は通常ファイル未確認、-1 は通常ファイル確認済みだがサイズ不明として区別する。
                    long curOrig = await ops.GetVerifiedRemoteSizeAsync(remotePath, ct);
                    if (curOrig < -1)
                    {
                        var recheckMain = await ops.CheckMainExistsAsync(remotePath, ct);
                        if (recheckMain == RemoteFileExistence.DirectoryConflict)
                        {
                            explicitUserAbort = true;
                            journal.State = UploadJournalState.TempUploaded;
                            UploadRecoveryJournal.UpsertStrict(journal);
                            throw new NonRetryableTransferException(
                                SafeUploadOutcome.RecoveryRequired,
                                $"退避直前の種類再確認で同名ディレクトリを検出したため退避リネームを中止しました: {remotePath}");
                        }
                        if (recheckMain == RemoteFileExistence.NotFound)
                        {
                            ops.OnMainConfirmedNotFound?.Invoke();
                            existsNow = RemoteFileExistence.NotFound;
                        }
                        else
                        {
                            journal.State = UploadJournalState.CommitStateUnknown;
                            journal.Note = $"退避直前の通常ファイル種類確認に失敗したためリネームを中止しました (sizeCode={curOrig}, state={recheckMain})。";
                            UploadRecoveryJournal.UpsertStrict(journal);
                            throw new NonRetryableTransferException(
                                SafeUploadOutcome.CommitStateUnknown,
                                $"退避直前の通常ファイル種類確認に失敗したため退避リネームを中止しました (state={recheckMain}): {remotePath}");
                        }
                    }
                    else if (curOrig == -1)
                    {
                        var recheckMain = await ops.CheckMainExistsAsync(remotePath, ct);
                        if (recheckMain == RemoteFileExistence.DirectoryConflict)
                        {
                            explicitUserAbort = true;
                            journal.State = UploadJournalState.TempUploaded;
                            UploadRecoveryJournal.UpsertStrict(journal);
                            throw new NonRetryableTransferException(
                                SafeUploadOutcome.RecoveryRequired,
                                $"退避直前の再確認で同名ディレクトリを検出したため退避リネームを中止しました: {remotePath}");
                        }
                        if (recheckMain == RemoteFileExistence.NotFound)
                        {
                            ops.OnMainConfirmedNotFound?.Invoke();
                            existsNow = RemoteFileExistence.NotFound;
                        }
                        else if (recheckMain != RemoteFileExistence.Exists)
                        {
                            journal.State = UploadJournalState.CommitStateUnknown;
                            UploadRecoveryJournal.UpsertStrict(journal);
                            throw new NonRetryableTransferException(
                                SafeUploadOutcome.CommitStateUnknown,
                                $"退避直前の存在状態が不確定のため退避リネームを中止しました (state={recheckMain}): {remotePath}");
                        }
                    }

                    if (existsNow == RemoteFileExistence.Exists && ops.EnsureBackupMatchesSizeBeforeStagingAsync != null)
                    {
                        // P1-02 / P2-03: 退避直前に取得した実サイズ(curOrig)が直近のバックアップスナップショットと一致しているか検証し、
                        // 不一致時は再バックアップを実行して確定した最新サイズ(backupVerifiedSize)を curOrig / journal.OriginalSize へ反映する
                        var (backupSyncState, backupVerifiedSize) = await ops.EnsureBackupMatchesSizeBeforeStagingAsync(curOrig, ct);
                        if (backupSyncState == RemoteFileExistence.NotFound)
                        {
                            ops.OnMainConfirmedNotFound?.Invoke();
                            existsNow = RemoteFileExistence.NotFound;
                        }
                        else if (backupSyncState != RemoteFileExistence.Exists)
                        {
                            journal.State = UploadJournalState.CommitStateUnknown;
                            UploadRecoveryJournal.UpsertStrict(journal);
                            throw new NonRetryableTransferException(
                                backupSyncState == RemoteFileExistence.DirectoryConflict
                                    ? SafeUploadOutcome.RecoveryRequired
                                    : SafeUploadOutcome.CommitStateUnknown,
                                $"退避直前のバックアップ整合確認で通常ファイルを確認できませんでした (state={backupSyncState}): {remotePath}");
                        }
                        else if (backupVerifiedSize >= 0)
                        {
                            curOrig = backupVerifiedSize;
                        }
                    }

                    if (existsNow == RemoteFileExistence.Exists)
                    {
                        var effectiveReservedArchivePaths = reservedArchiveRemotePaths ?? remoteArchiveBatchContext?.ReservedArchiveRemotePaths;
                        if (preserveOldOnServer)
                        {
                            // P1-01 / P2-03 (v0.8.2): 排他予約(SecondaryRemotePath) -> 不存在確認 -> 復旧対象昇格(OldRemotePath + OldStagedPending)を2段階で実行する。
                            try
                            {
                                oldRemote = await ResolveUniqueRemoteArchiveDestinationAsync(
                                    journal,
                                    remotePath,
                                    remoteArchiveConfig!,
                                    archiveTimestampTag,
                                    curOrig,
                                    ops,
                                    effectiveReservedArchivePaths,
                                    ct,
                                    remoteArchiveBatchContext,
                                    connInfo);
                            }
                            catch
                            {
                                journal.SecondaryRemotePath = "";
                                journal.OldRemotePath = canonicalInitialOldRemote;
                                journal.State = UploadJournalState.TempUploaded;
                                UploadRecoveryJournal.UpsertStrict(journal);
                                throw;
                            }

                            // P2-09 (v0.9.1): 退避先確保・予約の間に MAIN が変化していないか直前再確認する
                            long postReserveOrig = await ops.GetVerifiedRemoteSizeAsync(remotePath, ct);
                            if (postReserveOrig < -1)
                            {
                                var recheckAfterReserve = await ops.CheckMainExistsAsync(remotePath, ct);
                                if (recheckAfterReserve == RemoteFileExistence.NotFound)
                                {
                                    effectiveReservedArchivePaths?.TryRemove(oldRemote, out _);
                                    ops.OnMainConfirmedNotFound?.Invoke();
                                    existsNow = RemoteFileExistence.NotFound;
                                    journal.SecondaryRemotePath = "";
                                    journal.OldRemotePath = canonicalInitialOldRemote;
                                    journal.State = UploadJournalState.TempUploaded;
                                    UploadRecoveryJournal.UpsertStrict(journal);
                                }
                                else if (recheckAfterReserve == RemoteFileExistence.DirectoryConflict)
                                {
                                    effectiveReservedArchivePaths?.TryRemove(oldRemote, out _);
                                    explicitUserAbort = true;
                                    journal.SecondaryRemotePath = "";
                                    journal.OldRemotePath = canonicalInitialOldRemote;
                                    journal.State = UploadJournalState.TempUploaded;
                                    UploadRecoveryJournal.UpsertStrict(journal);
                                    throw new NonRetryableTransferException(
                                        SafeUploadOutcome.RecoveryRequired,
                                        $"退避先確保後の直前再確認で同名ディレクトリを検出したため退避リネームを中止しました: {remotePath}");
                                }
                                else
                                {
                                    effectiveReservedArchivePaths?.TryRemove(oldRemote, out _);
                                    journal.SecondaryRemotePath = "";
                                    journal.OldRemotePath = canonicalInitialOldRemote;
                                    journal.State = UploadJournalState.CommitStateUnknown;
                                    UploadRecoveryJournal.UpsertStrict(journal);
                                    throw new NonRetryableTransferException(
                                        SafeUploadOutcome.CommitStateUnknown,
                                        $"退避先確保後の直前再確認で通常ファイルを確認できなかったため中止しました (state={recheckAfterReserve}): {remotePath}");
                                }
                            }
                            else if (postReserveOrig == -1)
                            {
                                var recheckAfterReserve = await ops.CheckMainExistsAsync(remotePath, ct);
                                if (recheckAfterReserve == RemoteFileExistence.NotFound)
                                {
                                    effectiveReservedArchivePaths?.TryRemove(oldRemote, out _);
                                    ops.OnMainConfirmedNotFound?.Invoke();
                                    existsNow = RemoteFileExistence.NotFound;
                                    journal.SecondaryRemotePath = "";
                                    journal.OldRemotePath = canonicalInitialOldRemote;
                                    journal.State = UploadJournalState.TempUploaded;
                                    UploadRecoveryJournal.UpsertStrict(journal);
                                }
                                else if (recheckAfterReserve == RemoteFileExistence.DirectoryConflict)
                                {
                                    effectiveReservedArchivePaths?.TryRemove(oldRemote, out _);
                                    explicitUserAbort = true;
                                    journal.SecondaryRemotePath = "";
                                    journal.OldRemotePath = canonicalInitialOldRemote;
                                    journal.State = UploadJournalState.TempUploaded;
                                    UploadRecoveryJournal.UpsertStrict(journal);
                                    throw new NonRetryableTransferException(
                                        SafeUploadOutcome.RecoveryRequired,
                                        $"退避先確保後の再確認で同名ディレクトリを検出したため退避リネームを中止しました: {remotePath}");
                                }
                                else if (recheckAfterReserve != RemoteFileExistence.Exists)
                                {
                                    effectiveReservedArchivePaths?.TryRemove(oldRemote, out _);
                                    journal.SecondaryRemotePath = "";
                                    journal.OldRemotePath = canonicalInitialOldRemote;
                                    journal.State = UploadJournalState.CommitStateUnknown;
                                    UploadRecoveryJournal.UpsertStrict(journal);
                                    throw new NonRetryableTransferException(
                                        SafeUploadOutcome.CommitStateUnknown,
                                        $"退避先確保後の存在状態が不確定のため退避リネームを中止しました (state={recheckAfterReserve}): {remotePath}");
                                }
                                else if (postReserveOrig != curOrig)
                                {
                                    curOrig = -1;
                                    if (ops.EnsureBackupMatchesSizeBeforeStagingAsync != null)
                                    {
                                        var (rebackupSt, rebackupSz) = await ops.EnsureBackupMatchesSizeBeforeStagingAsync(curOrig, ct);
                                        if (rebackupSt == RemoteFileExistence.NotFound)
                                        {
                                            effectiveReservedArchivePaths?.TryRemove(oldRemote, out _);
                                            ops.OnMainConfirmedNotFound?.Invoke();
                                            existsNow = RemoteFileExistence.NotFound;
                                            journal.SecondaryRemotePath = "";
                                            journal.OldRemotePath = canonicalInitialOldRemote;
                                            journal.State = UploadJournalState.TempUploaded;
                                            UploadRecoveryJournal.UpsertStrict(journal);
                                        }
                                        else if (rebackupSt != RemoteFileExistence.Exists)
                                        {
                                            effectiveReservedArchivePaths?.TryRemove(oldRemote, out _);
                                            journal.SecondaryRemotePath = "";
                                            journal.OldRemotePath = canonicalInitialOldRemote;
                                            journal.State = UploadJournalState.CommitStateUnknown;
                                            UploadRecoveryJournal.UpsertStrict(journal);
                                            throw new NonRetryableTransferException(
                                                rebackupSt == RemoteFileExistence.DirectoryConflict
                                                    ? SafeUploadOutcome.RecoveryRequired
                                                    : SafeUploadOutcome.CommitStateUnknown,
                                                $"退避先確保後の再バックアップ確認で通常ファイルを確認できませんでした (state={rebackupSt}): {remotePath}");
                                        }
                                        else if (rebackupSz >= 0)
                                        {
                                            curOrig = rebackupSz;
                                        }
                                    }
                                    if (existsNow == RemoteFileExistence.Exists && curOrig >= 0 && curOrig != journal.OriginalSize)
                                    {
                                        journal.OriginalSize = curOrig;
                                        UploadRecoveryJournal.UpsertStrict(journal);
                                    }
                                }
                            }
                            else if (postReserveOrig != curOrig)
                            {
                                curOrig = postReserveOrig;
                                if (ops.EnsureBackupMatchesSizeBeforeStagingAsync != null)
                                {
                                    var (rebackupSt, rebackupSz) = await ops.EnsureBackupMatchesSizeBeforeStagingAsync(curOrig, ct);
                                    if (rebackupSt == RemoteFileExistence.NotFound)
                                    {
                                        effectiveReservedArchivePaths?.TryRemove(oldRemote, out _);
                                        ops.OnMainConfirmedNotFound?.Invoke();
                                        existsNow = RemoteFileExistence.NotFound;
                                        journal.SecondaryRemotePath = "";
                                        journal.OldRemotePath = canonicalInitialOldRemote;
                                        journal.State = UploadJournalState.TempUploaded;
                                        UploadRecoveryJournal.UpsertStrict(journal);
                                    }
                                    else if (rebackupSt != RemoteFileExistence.Exists)
                                    {
                                        effectiveReservedArchivePaths?.TryRemove(oldRemote, out _);
                                        journal.SecondaryRemotePath = "";
                                        journal.OldRemotePath = canonicalInitialOldRemote;
                                        journal.State = UploadJournalState.CommitStateUnknown;
                                        UploadRecoveryJournal.UpsertStrict(journal);
                                        throw new NonRetryableTransferException(
                                            rebackupSt == RemoteFileExistence.DirectoryConflict
                                                ? SafeUploadOutcome.RecoveryRequired
                                                : SafeUploadOutcome.CommitStateUnknown,
                                            $"退避先確保後の再バックアップ確認で通常ファイルを確認できませんでした (state={rebackupSt}): {remotePath}");
                                    }
                                    else if (rebackupSz >= 0)
                                    {
                                        curOrig = rebackupSz;
                                    }
                                }

                                if (existsNow == RemoteFileExistence.Exists && curOrig >= 0 && curOrig != journal.OriginalSize)
                                {
                                    journal.OriginalSize = curOrig;
                                    UploadRecoveryJournal.UpsertStrict(journal);
                                }
                            }
                        }
                        else if (curOrig >= 0 && curOrig != journal.OriginalSize)
                        {
                            journal.OriginalSize = curOrig;
                            UploadRecoveryJournal.UpsertStrict(journal);
                        }

                        if (existsNow == RemoteFileExistence.Exists)
                        {
                        try
                        {
                            await ops.RenameAsync(remotePath, oldRemote, ct);
                            stagedOldConfirmed = true;
                        }
                        catch (RemoteRenameCopySucceededDeleteFailedException copyDelStageEx)
                        {
                            journal.State = UploadJournalState.CommitStateUnknown;
                            journal.Note = $"旧ファイル退避コピー後の元ファイル削除に失敗したため保護停止しました: {copyDelStageEx.Message}";
                            UploadRecoveryJournal.UpsertStrict(journal);
                            throw new NonRetryableTransferException(
                                SafeUploadOutcome.CommitStateUnknown,
                                $"旧ファイル退避コピー後の元ファイル削除に失敗したため自動再試行を停止しました: {remotePath}",
                                copyDelStageEx);
                        }
                        catch (Exception renameOldEx)
                        {
                            var stageConf = await ops.ConfirmOldStagedAsync(remotePath, oldRemote);
                            if (stageConf == OldStageConfirmation.ConfirmedStaged)
                            {
                                stagedOldConfirmed = true;
                            }
                            else if (stageConf == OldStageConfirmation.Unknown)
                            {
                                journal.State = UploadJournalState.CommitStateUnknown;
                                UploadRecoveryJournal.UpsertStrict(journal);
                                throw new NonRetryableTransferException(
                                    SafeUploadOutcome.CommitStateUnknown,
                                    $"既存ファイル退避リネーム後の実状態を確認できないため自動再試行を停止しました: {remotePath}",
                                    renameOldEx);
                            }
                            else
                            {
                                effectiveReservedArchivePaths?.TryRemove(oldRemote, out _);
                                if (preserveOldOnServer)
                                {
                                    journal.SecondaryRemotePath = "";
                                    journal.OldRemotePath = canonicalInitialOldRemote;
                                    journal.State = UploadJournalState.TempUploaded;
                                    UploadRecoveryJournal.UpsertStrict(journal);
                                    string modeHint = remoteArchiveConfig!.Mode == RemoteOldFileArchiveMode.MoveToTrashDir
                                        ? "（クロスディレクトリ移動に非対応のサーバーでは「同フォルダに改名 (.bak)」をご利用ください）"
                                        : "";
                                    throw new NonRetryableTransferException(
                                        SafeUploadOutcome.RecoveryRequired,
                                        $"サーバー側旧ファイル保存 ({remotePath} -> {oldRemote}) に失敗したため上書きを中止しました{modeHint}: {renameOldEx.Message}",
                                        renameOldEx);
                                }
                                throw new IOException($"既存ファイルの安全退避リネームに失敗しました: {renameOldEx.Message}", renameOldEx);
                            }
                        }

                        SyncLocalBackupMetadataToJournal(existingFileStaged: stagedOldConfirmed);
                        journal.State = UploadJournalState.OldStagedConfirmed;
                        UploadRecoveryJournal.UpsertStrict(journal);

                        if (stagedOldConfirmed && ops.BackupStagedOldBeforeFinalSwapAsync != null)
                        {
                            await ops.BackupStagedOldBeforeFinalSwapAsync(oldRemote, curOrig, ct);
                            SyncLocalBackupMetadataToJournal(existingFileStaged: true);
                            UploadRecoveryJournal.UpsertStrict(journal);
                        }
                        }
                    }
                }

                async Task EnsureMainStillAbsentBeforeFinalSwapAsync(string checkLabel)
                {
                    var mainState = await ops.CheckMainExistsAsync(remotePath, ct);
                    if (mainState == RemoteFileExistence.NotFound) return;

                    if (stagedOldConfirmed)
                    {
                        journal.State = UploadJournalState.ManualReviewRequired;
                        journal.Note = $"旧ファイル退避後の{checkLabel}直前に本ファイルパスで予期しない状態({mainState})を検出したため、上書き・強制ロールバックを行わず全候補(MAIN/OLD/TEMP)を保護しました。";
                        UploadRecoveryJournal.UpsertStrict(journal);
                        log($"[要手動確認] {checkLabel}直前に本ファイルパスの変化を検知したため保護停止しました ({mainState}): {remotePath}");
                        throw new NonRetryableTransferException(
                            SafeUploadOutcome.CommitStateUnknown,
                            $"旧ファイル退避後の{checkLabel}直前に本ファイルパスで予期しない状態({mainState})を検出したため、全候補を保護して停止しました: {remotePath}");
                    }

                    if (mainState == RemoteFileExistence.DirectoryConflict)
                    {
                        explicitUserAbort = true;
                        journal.State = UploadJournalState.TempUploaded;
                        UploadRecoveryJournal.UpsertStrict(journal);
                        throw new NonRetryableTransferException(
                            SafeUploadOutcome.RecoveryRequired,
                            $"{checkLabel}直前にアップロード先で同名ディレクトリを検出したため切替を中止しました: {remotePath}");
                    }

                    journal.State = UploadJournalState.ManualReviewRequired;
                    journal.Note = $"{checkLabel}直前に本ファイルパスで予期しない状態({mainState})を検出したため、無確認上書きを行わず保護停止しました。";
                    UploadRecoveryJournal.UpsertStrict(journal);
                    log($"[要手動確認] {checkLabel}直前に本ファイルパスの変化を検知したため保護停止しました ({mainState}): {remotePath}");
                    throw new NonRetryableTransferException(
                        mainState == RemoteFileExistence.Exists
                            ? SafeUploadOutcome.RecoveryRequired
                            : SafeUploadOutcome.CommitStateUnknown,
                        $"{checkLabel}直前に本ファイルパスで予期しない状態({mainState})を検出したため、切替を中止して保護しました: {remotePath}");
                }

                // P1-01 / P2-01 (v1.2.4):
                // 1) まず一時ファイルの種類・サイズを検証（異常時は自動ロールバックへ接続）
                // 2) ローカル退避ファイルが改変・消失していれば oldRemote から再退避し、再退避中の一時ファイル変化も再検証 (P2-01)
                // 3) すべてのネットワーク検証が終わった「直後（RenameAsync 直前）」に MAIN の不在を最終確認し、
                //    サイズ確認や再退避の待機中に他担当者が作成した新ファイル D の無確認上書きを防止する (P1-01)
                await EnsureTempReadyBeforeSwapAsync("最終切替", allowRollbackOnFailure: stagedOldConfirmed);

                if (stagedOldConfirmed &&
                    ops.BackupStagedOldBeforeFinalSwapAsync != null &&
                    ops.VerifyLocalBackupStillIntactBeforeSwap != null &&
                    !ops.VerifyLocalBackupStillIntactBeforeSwap())
                {
                    log($"[最終切替前バックアップ再検証] 最終確認待機中にローカル退避ファイルの変更または消失を検知したため再退避します: {remotePath}");
                    await ops.BackupStagedOldBeforeFinalSwapAsync(oldRemote, journal.OriginalSize, ct);
                    if (!ops.VerifyLocalBackupStillIntactBeforeSwap())
                    {
                        throw new IOException($"最終切替直前のローカルバックアップ整合確認に失敗したため切替を中止しました: {remotePath}");
                    }
                    // P2-01 (v1.2.4): 再退避の間に一時ファイルが短縮・破損していないか切替前に再検証
                    await EnsureTempReadyBeforeSwapAsync("再退避後・最終切替", allowRollbackOnFailure: stagedOldConfirmed);
                }

                // P1-02 (v1.2.5): ローカル退避ファイルの大容量 SHA-256 照合は既に EnsureMainStillAbsentBeforeFinalSwapAsync の前で完了済み。
                // ここでは最終不在確認の直後に即座に RenameAsync へ進み、大容量ローカル照合中に別担当者のファイル D が紛れ込む窓を根絶する。
                // （最終不在確認・リネーム中のローカル控え消失は、oldRemote を削除する前の保護ループ＋DeleteFile 直前ガードで確実に再退避・保護する）
                await EnsureMainStillAbsentBeforeFinalSwapAsync("最終切替");

                if (preserveOldOnServer && !stagedOldConfirmed && journal.State == UploadJournalState.TempUploaded)
                {
                    journal.State = UploadJournalState.OldStagedPending;
                    UploadRecoveryJournal.UpsertStrict(journal);
                }

                bool finalSwapTempCleanupPending = false;
                long stagedCopyVerifiedSize = -1;
                try
                {
                    await ops.RenameAsync(tempRemote, remotePath, ct);
                    needsTempCleanup = false;
                }
                catch (RemoteRenameCopySucceededDeleteFailedException copyDelFinalEx)
                {
                    log($"[最終切替済み・一時ファイル清掃] {remotePath}: {copyDelFinalEx.Message}");
                    stagedCopyVerifiedSize = copyDelFinalEx.VerifiedDestinationSize;
                    bool cleanedFinalTmp = await ops.TryDeleteTempWithReconnectAsync(tempRemote);
                    needsTempCleanup = false;
                    finalSwapTempCleanupPending = !cleanedFinalTmp;
                }
                catch (Exception swapRenameEx)
                {
                    var (swapConfirmed, _) = await ops.VerifyDirectSwapOutcomeAsync(tempRemote, remotePath, expectedLocalSize);
                    if (swapConfirmed)
                    {
                        needsTempCleanup = false;
                    }
                    else
                    {
                        throw new IOException($"新ファイルへのリネーム切替に失敗しました: {swapRenameEx.Message}", swapRenameEx);
                    }
                }

                // P2-06 (v1.2.6) / P1-01 (v1.2.7) / P2-01 (v1.2.8): 最終リネーム直後に最新の PC バックアップ情報ごと Swapped を永続記録する
                SyncLocalBackupMetadataToJournal(existingFileStaged: stagedOldConfirmed);
                journal.State = UploadJournalState.Swapped;
                UploadRecoveryJournal.UpsertStrict(journal);

                // P1-01 / P2-01 / P2-03 / P2-06 (v1.2.6): 公開直後・旧版削除前に公開サイズを検証する。
                // 1) 照会失敗・種別不明 (< 0) の場合 (P2-01): 良品や他者のフォルダを絶対に改名・削除せず ManualReviewRequired で保護
                // 2) 期待より大きいサイズ (> expected) または内容がローカル先頭と不一致の場合 (P1-01): 別担当者の更新 D のため絶対に改名・削除せず旧版 A も保持
                // 3) 0 < publishedSize < expected かつ送信元の先頭プレフィックスとバイト一致が確定した場合のみ、短縮不良ファイルを隔離し旧版 A を復元
                if (expectedLocalSize >= 0)
                {
                    long publishedSize = stagedCopyVerifiedSize;
                    if (publishedSize < 0 && ops.VerifyPublishedMainSizeAsync != null)
                    {
                        try
                        {
                            publishedSize = await ops.VerifyPublishedMainSizeAsync(remotePath, ct);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            string cancelNote = stagedOldConfirmed
                                ? $"ファイル ({remotePath}) はサーバーへ公開切替済みですが、公開後のサイズ確認中にキャンセルされました（サーバー側には反映済みの可能性があります）。旧版 ({oldRemote}) を削除せず保護しました。「コマンド → 復旧保留の確認・解決...」から確認してください。"
                                : $"ファイル ({remotePath}) はサーバーへ公開切替済みですが、公開後のサイズ確認中にキャンセルされました（サーバー側には反映済みの可能性があります）。";
                            journal.State = UploadJournalState.ManualReviewRequired;
                            journal.Note = cancelNote;
                            UploadRecoveryJournal.UpsertStrict(journal);
                            log($"[公開後確認中断] {cancelNote}");
                            throw new NonRetryableTransferException(SafeUploadOutcome.CommitStateUnknown, cancelNote);
                        }
                    }

                    if (publishedSize < 0 && ops.VerifyPublishedMainSizeAsync != null)
                    {
                        string msg = stagedOldConfirmed
                            ? $"公開切替は実行されましたが、公開後のファイルサイズ／種別を確認できませんでした (状態コード={publishedSize})。現在の公開先 ({remotePath}) を変更せず、旧版 ({oldRemote}) も削除せずに保護しました: {remotePath}"
                            : $"公開切替は実行されましたが、公開後のファイルサイズ／種別を確認できませんでした (状態コード={publishedSize}): {remotePath}";
                        journal.State = UploadJournalState.ManualReviewRequired;
                        journal.Note = msg;
                        UploadRecoveryJournal.UpsertStrict(journal);
                        log($"[公開後検証保留] {msg}");
                        throw new NonRetryableTransferException(SafeUploadOutcome.CommitStateUnknown, msg);
                    }
                    else if (publishedSize >= 0 && publishedSize != expectedLocalSize)
                    {
                        bool? isConfirmedTruncatedPrefix = null;
                        if (publishedSize > 0 && publishedSize < expectedLocalSize)
                        {
                            isConfirmedTruncatedPrefix = ops.VerifyPublishedMatchesLocalPrefixAsync != null
                                ? await ops.VerifyPublishedMatchesLocalPrefixAsync(remotePath, localPath, publishedSize, CancellationToken.None)
                                : true;
                        }

                        if (stagedOldConfirmed && isConfirmedTruncatedPrefix == true)
                        {
                            string msg = $"公開直後の不完全な短縮ファイルを検知しました (期待={expectedLocalSize} B / 実測={publishedSize} B): {remotePath}";
                            log($"[公開後サイズ不一致・ロールバック] {msg}");
                            bool quarantinedTruncated = false;
                            try
                            {
                                await ops.RenameAsync(remotePath, tempRemote, CancellationToken.None);
                                needsTempCleanup = true;
                                quarantinedTruncated = true;
                            }
                            catch (Exception qEx)
                            {
                                log($"[公開後サイズ不一致・退避失敗] 不完全ファイル ({remotePath}) の隔離に失敗しました: {qEx.Message}");
                            }

                            if (quarantinedTruncated)
                            {
                                throw new TempIntegrityBeforeFinalSwapException(msg);
                            }

                            journal.State = UploadJournalState.ManualReviewRequired;
                            journal.Note = $"{msg} 不完全ファイルを隔離できなかったため、旧版 ({oldRemote}) を削除せず保護しました。";
                            UploadRecoveryJournal.UpsertStrict(journal);
                            throw new NonRetryableTransferException(
                                SafeUploadOutcome.RecoveryRequired,
                                $"{msg} 旧版をサーバー上 ({oldRemote}) に保護しました。「コマンド → 復旧保留の確認・解決...」から復元してください。");
                        }

                        // P1-01 (v1.2.6): 別担当者の更新 D（サイズ増大・内容不一致・判別不能）は絶対に改名・削除せず、旧版 A も保持して競合を通知
                        string conflictMsg = stagedOldConfirmed
                            ? $"公開直後に想定サイズ ({expectedLocalSize} B) と異なるファイル ({publishedSize} B) を検知しました（他担当者による同時更新の可能性があります）。現在の公開ファイル ({remotePath}) は削除・改名せず保持し、旧版 ({oldRemote}) も削除せずに保護しました。「コマンド → 復旧保留の確認・解決...」から確認してください。"
                            : $"公開直後に想定サイズ ({expectedLocalSize} B) と異なるファイル ({publishedSize} B) を検知しました（他担当者による同時更新の可能性があります）。現在の公開ファイル ({remotePath}) は削除・改名せず保護しました。";
                        journal.State = UploadJournalState.ManualReviewRequired;
                        journal.Note = conflictMsg;
                        UploadRecoveryJournal.UpsertStrict(journal);
                        log($"[公開後競合保護] {conflictMsg}");
                        throw new NonRetryableTransferException(SafeUploadOutcome.CommitStateUnknown, conflictMsg);
                    }
                }

                if (stagedOldConfirmed)
                {
                    async Task EnsureLocalBackupIntactOrProtectOldAsync(string triggerContext)
                    {
                        if (ops.BackupStagedOldBeforeFinalSwapAsync == null ||
                            ops.VerifyLocalBackupStillIntactBeforeSwap == null ||
                            ops.VerifyLocalBackupStillIntactBeforeSwap())
                        {
                            return;
                        }

                        log($"[旧ファイル削除前バックアップ再検証] {triggerContext}にローカル退避ファイルの不整合を検知したため、サーバー上の旧版 ({oldRemote}) から再退避します: {remotePath}");
                        bool recoveredLocalBackup = false;
                        string? rebackupErr = null;
                        try
                        {
                            await ops.BackupStagedOldBeforeFinalSwapAsync(oldRemote, journal.OriginalSize, CancellationToken.None);
                            SyncLocalBackupMetadataToJournal(existingFileStaged: true);
                            UploadRecoveryJournal.UpsertStrict(journal);
                            recoveredLocalBackup = ops.VerifyLocalBackupStillIntactBeforeSwap();
                        }
                        catch (Exception rbEx)
                        {
                            rebackupErr = rbEx.Message;
                        }

                        if (!recoveredLocalBackup)
                        {
                            string serverArchiveNote = preserveOldOnServer
                                ? $"サーバー側旧版 ({oldRemote}) は保存済みですが、PC 側自動バックアップの再取得に失敗しました"
                                : $"新ファイルへの切替後にローカル退避ファイルの消失・改変を検知し再退避できなかったため、旧版をサーバー上 ({oldRemote}) へ削除せず保護しました";
                            journal.State = UploadJournalState.ManualReviewRequired;
                            journal.Note = $"{serverArchiveNote}。{(string.IsNullOrEmpty(rebackupErr) ? "" : $" ({rebackupErr})")}";
                            UploadRecoveryJournal.UpsertStrict(journal);
                            log($"[旧版保護] {serverArchiveNote}: {remotePath}");
                            throw new NonRetryableTransferException(
                                SafeUploadOutcome.RecoveryRequired,
                                $"{serverArchiveNote} ({remotePath})。「コマンド → 復旧保留の確認・解決...」から確認してください。");
                        }
                    }

                    if (preserveOldOnServer)
                    {
                        // P2-04 (v1.2.6): サーバー側旧版保存を併用している場合も、PC 側バックアップが有効なら消失・改変時にサーバー旧版から再取得する
                        await EnsureLocalBackupIntactOrProtectOldAsync("サーバー旧版保存併用・切替直後");
                        log($"[サーバー側旧ファイル保存] {remotePath} -> {oldRemote}");
                    }
                    else
                    {
                        // P2-02 (v1.2.5): 削除前照会・DeleteFile 直前のガード (PreDeleteBackupGuardFailedException) も含め、
                        // ローカル控えが健全であることを確認できるまで oldRemote を絶対に削除しない。
                        bool oldCleaned = false;
                        for (int cleanPass = 0; cleanPass < 2; cleanPass++)
                        {
                            await EnsureLocalBackupIntactOrProtectOldAsync(cleanPass == 0 ? "切替直後" : "削除前照会中");
                            try
                            {
                                oldCleaned = await ops.DeleteOldAndVerifyGoneAsync(oldRemote, CancellationToken.None);
                                break;
                            }
                            catch (PreDeleteBackupGuardFailedException)
                            {
                                if (cleanPass == 0)
                                {
                                    continue;
                                }
                                journal.State = UploadJournalState.ManualReviewRequired;
                                journal.Note = $"旧退避ファイル削除直前の照会中にローカル控えの不整合が継続したため、旧版をサーバー上 ({oldRemote}) に保護しました。";
                                UploadRecoveryJournal.UpsertStrict(journal);
                                log($"[旧版保護] 削除直前ガードによりサーバー上の旧版 ({oldRemote}) を削除せず保護しました: {remotePath}");
                                throw new NonRetryableTransferException(
                                    SafeUploadOutcome.RecoveryRequired,
                                    $"新ファイル ({remotePath}) へ切り替わりましたが、旧退避ファイルの削除直前にローカルバックアップが失われたため、旧版をサーバー上 ({oldRemote}) に保護しました。「コマンド → 復旧保留の確認・解決...」から確認してください。");
                            }
                        }

                        if (!oldCleaned)
                        {
                            journal.State = UploadJournalState.OldCleanupPending;
                            UploadRecoveryJournal.UpsertStrict(journal);
                            log($"[清掃予約] 新ファイルへの切替は完了しましたが、旧退避ファイルの削除を次回接続時へ保留しました: {oldRemote}");
                            return SafeUploadOutcome.Completed;
                        }
                    }
                }

                if (finalSwapTempCleanupPending)
                {
                    // P1-02 (v0.9.2): 切替済み(Swapped)のまま保持することで、サーバー側旧ファイル自動保存のアーカイブが残存していても
                    // 次回自動復旧が ManualReviewRequired へ誤昇格せず、アーカイブ保護＋残留 TEMP 清掃を完了できる。
                    journal.State = UploadJournalState.Swapped;
                    journal.Note = "最終切替のコピーは完了しましたが、一時ファイルの削除を次回接続時へ保留しました。";
                    UploadRecoveryJournal.UpsertStrict(journal);
                    return SafeUploadOutcome.Completed;
                }

                UploadRecoveryJournal.RemoveStrict(journal.Id);
                journalRemoved = true;
                return SafeUploadOutcome.Completed;
            }
            catch (NonRetryableTransferException)
            {
                throw;
            }
            catch (Exception swapEx)
            {
                if (stagedOldConfirmed)
                {
                    journal.State = UploadJournalState.RollbackPending;
                    journal.Note = swapEx.Message;
                    UploadRecoveryJournal.UpsertStrict(journal);

                    var rollbackResult = await ops.TryRollbackOldAsync(oldRemote, remotePath, journal.OriginalSize);
                    if (rollbackResult == RollbackOutcome.Restored)
                    {
                        (reservedArchiveRemotePaths ?? remoteArchiveBatchContext?.ReservedArchiveRemotePaths)?.TryRemove(oldRemote, out _);
                        bool tempCleaned = !needsTempCleanup || await ops.TryDeleteTempWithReconnectAsync(tempRemote);
                        if (tempCleaned)
                        {
                            needsTempCleanup = false;
                            UploadRecoveryJournal.RemoveStrict(journal.Id);
                            journalRemoved = true;
                            log($"[自動ロールバック完了] 切替失敗のため既存ファイルを復元しました: {remotePath}");
                        }
                        else
                        {
                            journal.State = UploadJournalState.TempPendingCleanup;
                            UploadRecoveryJournal.UpsertStrict(journal);
                            log($"[自動ロールバック完了・一時ファイル回収予約] 既存ファイルは復元しました（一時ファイルは次回接続時に自動清掃します）: {remotePath}");
                        }
                    }
                    else if (rollbackResult == RollbackOutcome.Unknown)
                    {
                        journal.State = UploadJournalState.ManualReviewRequired;
                        journal.Note = $"ロールバック後の状態が不確定のため手動確認待ちで保護しました: {swapEx.Message}";
                        UploadRecoveryJournal.UpsertStrict(journal);
                        log($"[要手動確認] 切替失敗後の状態が不確定のため自動再試行を停止しました: {remotePath}");
                        throw new NonRetryableTransferException(
                            SafeUploadOutcome.CommitStateUnknown,
                            $"切替失敗後のロールバック状態が確定できないため自動再試行を停止しました（「コマンド → 復旧保留の確認・解決...」から確認してください）: {remotePath}",
                            swapEx);
                    }
                    else
                    {
                        log($"[重大・自動復旧予約] 既存ファイルの即時復元に失敗しました（自動再試行を停止し次回接続時に自動復旧します）: {oldRemote} -> {remotePath}");
                        throw new NonRetryableTransferException(
                            SafeUploadOutcome.RecoveryRequired,
                            $"既存ファイルのロールバック復元に失敗したため自動再試行を停止しました（復旧ジャーナル保持済み）: {remotePath}",
                            swapEx);
                    }
                }

                if (swapEx is OperationCanceledException) throw;
                if (swapEx is TempIntegrityBeforeFinalSwapException)
                {
                    throw new NonRetryableTransferException(
                        SafeUploadOutcome.CommitStateUnknown,
                        $"最終切替直前の一時ファイル異常を検知したため切替を中止しました（既存ファイル復元済み）: {swapEx.Message}",
                        swapEx);
                }
                throw new IOException($"安全アップロードのファイル切替に失敗しました: {swapEx.Message}", swapEx);
            }
        }
        catch (Exception ex)
        {
            bool canDeleteTempNow = false;
            if (needsTempCleanup)
            {
                if (tempConfirmedIncomplete)
                {
                    canDeleteTempNow = true;
                }
                else if (explicitUserAbort && journal.State is UploadJournalState.TempUploadPending or UploadJournalState.TempUploaded)
                {
                    canDeleteTempNow = true;
                }
                else if (journal.State is UploadJournalState.TempUploadPending
                         or UploadJournalState.TempPendingCleanup
                         or UploadJournalState.TempUploaded
                         or UploadJournalState.OldStagedPending
                         or UploadJournalState.OldStagedConfirmed)
                {
                    bool mainPresent = await ops.IsMainConfirmedPresentAsync(remotePath);
                    if (mainPresent)
                    {
                        canDeleteTempNow = true;
                    }
                    else if (!tempUploadTransferReturnedSuccess && IsLocalSourceStillIntact(localPath, expectedLocalSize))
                    {
                        canDeleteTempNow = true;
                    }
                    else if (!journalRemoved && journal.State is UploadJournalState.TempUploadPending or UploadJournalState.TempUploaded)
                    {
                        journal.State = UploadJournalState.ManualReviewRequired;
                        journal.Note = tempUploadTransferReturnedSuccess
                            ? "一時ファイルの転送後に検証または切替が中断され本ファイルを確認できなかったため、一時ファイルを削除せず保護しました。"
                            : "中断時に本ファイルおよびローカル送信元の整合を確認できなかったため、一時ファイルを削除せず保護しました。";
                        try { UploadRecoveryJournal.UpsertStrict(journal); } catch { }
                        log($"[一時ファイル保護] 復旧候補となり得る一時ファイルを自動削除せず保持しました: {tempRemote}");
                    }
                }
            }

            if (canDeleteTempNow)
            {
                bool deletedTemp = await ops.TryDeleteTempWithReconnectAsync(tempRemote);
                if (deletedTemp && !journalRemoved)
                {
                    bool safeToRemove = journal.State is UploadJournalState.TempUploadPending
                        or UploadJournalState.TempPendingCleanup
                        or UploadJournalState.TempUploaded;
                    if (safeToRemove)
                    {
                        UploadRecoveryJournal.RemoveStrict(journal.Id);
                        journalRemoved = true;
                    }
                }
                else if (!deletedTemp && !journalRemoved)
                {
                    if (journal.State is UploadJournalState.TempUploadPending or UploadJournalState.TempUploaded)
                    {
                        journal.State = UploadJournalState.TempPendingCleanup;
                        try { UploadRecoveryJournal.UpsertStrict(journal); } catch { }
                    }
                    log($"[一時ファイル回収予約] 切断のため一時ファイルを即時削除できませんでした（次回接続時に自動回収します）: {tempRemote}");
                }
            }

            if (!journalRemoved &&
                ex is not OperationCanceledException &&
                ex is not UploadSkippedByUserException &&
                ex is not NonRetryableTransferException)
            {
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"復旧保護のため自動再試行を停止しました（ジャーナル保持済み: {journal.State}）: {ex.Message}",
                    ex);
            }

            throw;
        }
        finally
        {
            if (!journalRemoved)
            {
                UploadRecoveryJournal.ReleaseClaimStrict(journal.Id);
            }
            else
            {
                UploadRecoveryJournal.UnmarkActiveInProcess(journal.Id);
            }
        }
    }

    private static bool IsLocalSourceStillIntact(string localPath, long expectedLocalSize)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath)) return false;
            if (expectedLocalSize < 0) return true;
            return new FileInfo(localPath).Length == expectedLocalSize;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> IsMainFileConfirmedPresentAsync(
        IRemoteStorageClient existingClient,
        FtpConnectionInfo connInfo,
        FtpProfile? profile,
        FtpEncryptionMode? lockedEnc,
        string remotePath)
    {
        if (existingClient.IsConnected)
        {
            try
            {
                return await CheckRemoteFileExistsThreeStateAsync(existingClient, remotePath, CancellationToken.None) == RemoteFileExistence.Exists;
            }
            catch { }
        }

        IRemoteStorageClient? checkClient = null;
        try
        {
            checkClient = CreateClient(connInfo);
            await ConnectClientAsync(checkClient, connInfo, profile, CancellationToken.None, lockedEnc);
            return await CheckRemoteFileExistsThreeStateAsync(checkClient, remotePath, CancellationToken.None) == RemoteFileExistence.Exists;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (checkClient != null) try { await checkClient.DisposeAsync(); } catch { }
        }
    }

    private static async Task<(bool ConfirmedSuccess, bool ConfirmedTempStillExists)> VerifyDirectSwapOutcomeAsync(
        IRemoteStorageClient existingClient,
        FtpConnectionInfo connInfo,
        FtpProfile? profile,
        FtpEncryptionMode? lockedEnc,
        string tempRemote,
        string remotePath,
        long expectedNewSize)
    {
        IRemoteStorageClient? freshClient = null;
        try
        {
            IRemoteStorageClient checkClient = existingClient;
            if (!checkClient.IsConnected)
            {
                freshClient = CreateClient(connInfo);
                await ConnectClientAsync(freshClient, connInfo, profile, CancellationToken.None, lockedEnc);
                checkClient = freshClient;
            }

            var tmpEx = await CheckRemoteFileExistsThreeStateAsync(checkClient, tempRemote, CancellationToken.None, isManagedInternalTempFile: true);
            if (tmpEx == RemoteFileExistence.Exists)
            {
                if (connInfo.Encryption.IsS3())
                {
                    return (false, false);
                }
                return (false, true);
            }

            if (tmpEx == RemoteFileExistence.NotFound)
            {
                var mainEx = await CheckRemoteFileExistsThreeStateAsync(checkClient, remotePath, CancellationToken.None);
                if (mainEx == RemoteFileExistence.Exists)
                {
                    if (expectedNewSize < 0) return (true, false);
                    long mainSz = await TryGetVerifiedRemoteFileSizeAsync(checkClient, remotePath, CancellationToken.None);
                    if (mainSz == expectedNewSize) return (true, false);
                }
            }

            return (false, false);
        }
        catch
        {
            return (false, false);
        }
        finally
        {
            if (freshClient != null) try { await freshClient.DisposeAsync(); } catch { }
        }
    }

    private static async Task<OldStageConfirmation> ConfirmOldStagedViaFreshConnectionAsync(
        FtpConnectionInfo connInfo,
        FtpProfile? profile,
        FtpEncryptionMode? lockedEnc,
        string remotePath,
        string oldRemote)
    {
        IRemoteStorageClient? checkClient = null;
        try
        {
            checkClient = CreateClient(connInfo);
            await ConnectClientAsync(checkClient, connInfo, profile, CancellationToken.None, lockedEnc);
            var oldEx = await CheckRemoteFileExistsThreeStateAsync(checkClient, oldRemote, CancellationToken.None, isManagedInternalTempFile: true);
            var mainEx = await CheckRemoteFileExistsThreeStateAsync(checkClient, remotePath, CancellationToken.None);
            if (oldEx == RemoteFileExistence.Exists && mainEx == RemoteFileExistence.NotFound)
                return OldStageConfirmation.ConfirmedStaged;
            if (oldEx == RemoteFileExistence.NotFound && mainEx == RemoteFileExistence.Exists)
                return OldStageConfirmation.ConfirmedNotStaged;
            return OldStageConfirmation.Unknown;
        }
        catch
        {
            return OldStageConfirmation.Unknown;
        }
        finally
        {
            if (checkClient != null) try { await checkClient.DisposeAsync(); } catch { }
        }
    }

    /// <summary>
    /// P1-04: 3状態ロールバック（Restored / Failed / Unknown）。
    /// 本ファイルの存在だけでは絶対に Restored とせず、必ず「退避ファイル存在＋本ファイル不在」を事前確認してからリネームし、
    /// 実行後に「本ファイル存在＋退避ファイル不在＋元サイズ一致」まで検証する。
    /// </summary>
    /// <summary>
    /// P1-01: ロールバックの 4 状態厳格判定コア。
    /// mainEx == NotFound かつ oldEx == Exists の場合のみ復元リネームを許可し、
    /// DirectoryConflict・Unknown・Exists 等のいかなる異常状態でもリネームを実行せず Unknown を返す。
    /// </summary>
    internal static async Task<RollbackOutcome> TryRollbackStagedOldFileCoreAsync(
        Func<string, bool, Task<RemoteFileExistence>> checkExistsAsync,
        Func<string, string, Task> renameAsync,
        Func<string, Task<long>> getVerifiedRemoteSizeAsync,
        string oldRemote,
        string remotePath,
        long expectedOriginalSize)
    {
        var mainEx = await checkExistsAsync(remotePath, false);
        var oldEx = await checkExistsAsync(oldRemote, true);

        if (mainEx != RemoteFileExistence.NotFound || oldEx != RemoteFileExistence.Exists)
            return RollbackOutcome.Unknown;

        await renameAsync(oldRemote, remotePath);

        var mainAfter = await checkExistsAsync(remotePath, false);
        var oldAfter = await checkExistsAsync(oldRemote, true);
        if (mainAfter != RemoteFileExistence.Exists || oldAfter != RemoteFileExistence.NotFound)
            return RollbackOutcome.Unknown;

        if (expectedOriginalSize >= 0)
        {
            long restoredSz = await getVerifiedRemoteSizeAsync(remotePath);
            if (restoredSz != expectedOriginalSize)
                return RollbackOutcome.Unknown;
        }

        return RollbackOutcome.Restored;
    }

    private static async Task<RollbackOutcome> TryRollbackStagedOldFileAsync(
        IRemoteStorageClient existingClient,
        FtpConnectionInfo connInfo,
        FtpProfile? profile,
        FtpEncryptionMode? lockedEnc,
        string oldRemote,
        string remotePath,
        long expectedOriginalSize,
        Action<string> log)
    {
        Task<RollbackOutcome> AttemptOnClientAsync(IRemoteStorageClient c) =>
            TryRollbackStagedOldFileCoreAsync(
                (path, isInternal) => CheckRemoteFileExistsThreeStateAsync(c, path, CancellationToken.None, isManagedInternalTempFile: isInternal),
                (src, dst) => c.RenameAsync(src, dst, CancellationToken.None, isDirectory: false),
                path => TryGetVerifiedRemoteFileSizeAsync(c, path, CancellationToken.None),
                oldRemote,
                remotePath,
                expectedOriginalSize);

        if (existingClient.IsConnected)
        {
            try
            {
                var r = await AttemptOnClientAsync(existingClient);
                if (r is RollbackOutcome.Restored or RollbackOutcome.Unknown) return r;
            }
            catch { }
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            IRemoteStorageClient? recoveryClient = null;
            try
            {
                if (attempt > 0) await Task.Delay(700);
                recoveryClient = CreateClient(connInfo);
                await ConnectClientAsync(recoveryClient, connInfo, profile, CancellationToken.None, lockedEnc);
                var r = await AttemptOnClientAsync(recoveryClient);
                if (r is RollbackOutcome.Restored or RollbackOutcome.Unknown) return r;
            }
            catch (Exception ex)
            {
                log($"[ロールバック再接続試行 {attempt + 1}/2 失敗] {remotePath}: {ex.Message}");
            }
            finally
            {
                if (recoveryClient != null) try { await recoveryClient.DisposeAsync(); } catch { }
            }
        }
        return RollbackOutcome.Failed;
    }

    private static async Task<bool> TryDeleteTempRemoteWithReconnectAsync(
        IRemoteStorageClient existingClient,
        FtpConnectionInfo connInfo,
        FtpProfile? profile,
        FtpEncryptionMode? lockedEnc,
        string tempRemote)
    {
        if (existingClient.IsConnected)
        {
            try
            {
                // P2-05: 既存接続上の一時ファイル清掃でも削除前に存在・種類を厳格確認
                if (await TryDeleteManagedFileStrictCoreAsync(
                        (path, isInternal, t) => CheckRemoteFileExistsThreeStateAsync(existingClient, path, t, isManagedInternalTempFile: isInternal),
                        (path, t) => existingClient.DeleteFileAsync(path, t),
                        tempRemote,
                        CancellationToken.None))
                {
                    return true;
                }
            }
            catch { }
        }

        IRemoteStorageClient? cleanClient = null;
        try
        {
            cleanClient = CreateClient(connInfo);
            await ConnectClientAsync(cleanClient, connInfo, profile, CancellationToken.None, lockedEnc);
            return await TryDeleteManagedFileStrictCoreAsync(
                (path, isInternal, t) => CheckRemoteFileExistsThreeStateAsync(cleanClient, path, t, isManagedInternalTempFile: isInternal),
                (path, t) => cleanClient.DeleteFileAsync(path, t),
                tempRemote,
                CancellationToken.None);
        }
        catch
        {
            return false;
        }
        finally
        {
            if (cleanClient != null) try { await cleanClient.DisposeAsync(); } catch { }
        }
    }

    /// <summary>
    /// P2-07: 上書き直前に、初回バックアップで保存したローカル実ファイルが引き続き存在・読み取り可能・サイズ一致しているか検証する。
    /// 削除・移動・NAS切断・サイズ変化が検出された場合は false を返し、再バックアップまたは安全停止へ誘導する。
    /// </summary>
    /// <summary>
    /// P1-02: 退避直前に取得した実リモートサイズと、直近のバックアップスナップショットおよび実ファイルの整合を判定する。
    /// </summary>
    internal static bool DoesBackupSnapshotMatchLiveSize(BackupFileSnapshot? snap, long liveRemoteSize)
    {
        if (snap == null || !snap.RemoteExisted) return false;
        if (liveRemoteSize < 0 || snap.RemoteSize < 0 || snap.RemoteSize != liveRemoteSize) return false;
        return IsExistingLocalBackupFileIntact(snap);
    }

    /// <summary>
    /// P1-03 (v1.2.5): 単発の上書き承認 (OverwriteOnce) が、自動再試行時点でも同じ版に対して有効かを判定する。
    /// ・承認時に表示したサイズまたは更新日時と現在値が異なる場合、あるいは現在メタデータを確認できない場合は false を返し再確認を強制する。
    /// </summary>
    /// <summary>
    /// P2-02 (v1.2.8): FTP の応答コードからメタデータ取得失敗の原因を
    /// 「非対応 (Unsupported)」「一時障害 (TransientError)」「不明 (Unknown)」の 3 状態へ分類する。
    /// </summary>
    internal static RemoteMetadataProbeStatus ClassifyFtpReplyCodeForMetadataProbe(string? replyCode)
    {
        string code = (replyCode ?? "").Trim();
        if (code is "500" or "501" or "502" or "504")
        {
            return RemoteMetadataProbeStatus.Unsupported;
        }
        if (code.StartsWith('4'))
        {
            return RemoteMetadataProbeStatus.TransientError;
        }
        return RemoteMetadataProbeStatus.Unknown;
    }

    /// <summary>
    /// P2-02 (v1.2.8): メタデータ取得例外から「非対応」「一時障害」「不明」を厳密分類する。
    /// </summary>
    internal static RemoteMetadataProbeStatus ClassifyMetadataProbeException(Exception ex)
    {
        if (ex is NotSupportedException)
        {
            return RemoteMetadataProbeStatus.Unsupported;
        }
        var rej = FindRemoteProtocolRejectionException(ex);
        if (rej != null)
        {
            return ClassifyFtpReplyCodeForMetadataProbe(rej.StatusCode);
        }
        var ftpEx = FindFtpCommandException(ex);
        if (ftpEx != null)
        {
            return ClassifyFtpReplyCodeForMetadataProbe(ftpEx.CompletionCode);
        }
        if (ex is IOException or TimeoutException)
        {
            return RemoteMetadataProbeStatus.TransientError;
        }
        return RemoteMetadataProbeStatus.Unknown;
    }

    /// <summary>
    /// P2-02 (v1.2.8): 構造化メタデータスナップショットに基づく単発上書き承認の一致判定。
    /// ・サーバーが SIZE / MDTM / SHA-256 のすべてに恒久非対応 (IsConfirmedMetadataUnsupported) かつ
    ///   利用者が「メタデータ確認不能」の警告を見て明示承認した同一試行直後に限り続行を許可する。
    /// ・一時障害 (TransientError) や原因不明 (Unknown) の場合は絶対に安全確認を緩和せず false を返す。
    /// ・自動再試行時 (isRetryAttempt == true) は SHA-256 一致がない限り必ず false を返し再確認を必須化する。
    /// </summary>
    internal static bool DoesSingleOverwriteApprovalStillMatch(
        bool hasSingleApproval,
        RemoteOverwriteMetadataSnapshot? approved,
        RemoteOverwriteMetadataSnapshot? live,
        bool isRetryAttempt,
        bool userAcknowledgedMetadataUnsupported)
    {
        if (!hasSingleApproval || approved == null || live == null) return false;
        if (approved.HasTransientError || live.HasTransientError) return false;

        if (approved.Sha256Status == RemoteMetadataProbeStatus.Succeeded)
        {
            return live.Sha256Status == RemoteMetadataProbeStatus.Succeeded &&
                   !string.IsNullOrWhiteSpace(approved.Sha256) &&
                   !string.IsNullOrWhiteSpace(live.Sha256) &&
                   string.Equals(approved.Sha256.Trim(), live.Sha256.Trim(), StringComparison.OrdinalIgnoreCase) &&
                   (approved.SizeStatus != RemoteMetadataProbeStatus.Succeeded || (live.SizeStatus == RemoteMetadataProbeStatus.Succeeded && live.Size == approved.Size)) &&
                   (approved.ModifiedStatus != RemoteMetadataProbeStatus.Succeeded || (live.ModifiedStatus == RemoteMetadataProbeStatus.Succeeded && live.ModifiedUtc == approved.ModifiedUtc));
        }

        if (isRetryAttempt)
        {
            return false;
        }

        if (!approved.HasAnyMetadata)
        {
            return userAcknowledgedMetadataUnsupported &&
                   approved.IsConfirmedMetadataUnsupported &&
                   live.IsConfirmedMetadataUnsupported;
        }

        if (approved.SizeStatus == RemoteMetadataProbeStatus.Succeeded &&
            (live.SizeStatus != RemoteMetadataProbeStatus.Succeeded || live.Size != approved.Size))
        {
            return false;
        }
        if (approved.ModifiedStatus == RemoteMetadataProbeStatus.Succeeded &&
            (live.ModifiedStatus != RemoteMetadataProbeStatus.Succeeded || live.ModifiedUtc != approved.ModifiedUtc))
        {
            return false;
        }
        if (approved.SizeStatus != RemoteMetadataProbeStatus.Succeeded && live.SizeStatus == RemoteMetadataProbeStatus.Succeeded)
        {
            return false;
        }
        if (approved.ModifiedStatus != RemoteMetadataProbeStatus.Succeeded && live.ModifiedStatus == RemoteMetadataProbeStatus.Succeeded)
        {
            return false;
        }
        if (live.Sha256Status == RemoteMetadataProbeStatus.Succeeded)
        {
            return false;
        }
        return true;
    }

    internal static bool DoesSingleOverwriteApprovalStillMatch(
        bool hasSingleApproval,
        long approvedRemoteSize,
        DateTime approvedRemoteModifiedUtc,
        long liveRemoteSize,
        DateTime liveRemoteModifiedUtc,
        string? approvedRemoteSha256 = null,
        string? liveRemoteSha256 = null,
        bool isRetryAttempt = false,
        bool allowWhenMetadataUnavailableOnSameAttempt = false)
    {
        if (!hasSingleApproval) return false;

        // P1-03 (v1.2.6): サーバー側 SHA-256 が取得できている場合は内容一致を最優先で検証し、
        // 同一秒・同サイズでの別内容更新 (C) を確実に検出する。
        bool hasApprovedSha = !string.IsNullOrWhiteSpace(approvedRemoteSha256);
        bool hasLiveSha = !string.IsNullOrWhiteSpace(liveRemoteSha256);
        if (hasApprovedSha)
        {
            if (!hasLiveSha || !string.Equals(approvedRemoteSha256!.Trim(), liveRemoteSha256!.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        else if (isRetryAttempt)
        {
            // P1-03 (v1.2.6): 自動再試行時に内容ハッシュ (SHA-256) で同一性を証明できない場合
            // （秒単位精度による同秒・同サイズ更新や更新時刻欠落のサーバー）は単発承認を再利用せず再確認を必須とする。
            return false;
        }

        bool hasApprovedSize = approvedRemoteSize >= 0;
        bool hasApprovedMod = approvedRemoteModifiedUtc > DateTime.MinValue;
        bool hasLiveSize = liveRemoteSize >= 0;
        bool hasLiveMod = liveRemoteModifiedUtc > DateTime.MinValue;

        if (!hasApprovedSize && !hasApprovedMod && !hasApprovedSha)
        {
            // P2-01 (v1.2.7): サーバーがサイズ・更新日時・SHA-256 のいずれも提供しない制限環境では、
            // 同一試行内で利用者が「不明」表示を確認して明示承認した直後に限り、現在も同様にメタデータ非提供であれば続行を許可する。
            // （自動再試行時は常に false で再確認を要求し、新たにメタデータが出現した場合も false で再確認する）
            return !isRetryAttempt && allowWhenMetadataUnavailableOnSameAttempt && !hasLiveSize && !hasLiveMod && !hasLiveSha;
        }

        if (hasApprovedSize && (!hasLiveSize || liveRemoteSize != approvedRemoteSize))
        {
            return false;
        }
        if (hasApprovedMod && (!hasLiveMod || liveRemoteModifiedUtc != approvedRemoteModifiedUtc))
        {
            return false;
        }
        if (!hasApprovedSize && hasLiveSize) return false;
        if (!hasApprovedMod && hasLiveMod) return false;
        return true;
    }

    /// <summary>
    /// P2-01 (v1.2.14): 256 KB チャンク単位で CancellationToken を監視しながらファイルの SHA-256 を算出する。
    /// 大容量バックアップ検証中でもミリ秒単位で安全中断可能。
    /// </summary>
    internal static string ComputeFileSha256Cancellable(FileStream fs, CancellationToken ct)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[262144];
        int read;
        while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            hasher.AppendData(buffer, 0, read);
        }
        ct.ThrowIfCancellationRequested();
        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
    }

    internal static bool IsExistingLocalBackupFileIntact(BackupFileSnapshot snap, CancellationToken ct = default)
    {
        if (!snap.RemoteExisted) return true;
        if (string.IsNullOrWhiteSpace(snap.BackupLocalPath)) return false;
        if (string.IsNullOrWhiteSpace(snap.Sha256)) return false;
        ct.ThrowIfCancellationRequested();
        try
        {
            if (!File.Exists(snap.BackupLocalPath)) return false;
            using var fs = new FileStream(snap.BackupLocalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (snap.RemoteSize >= 0 && fs.Length != snap.RemoteSize) return false;
            string actualSha = ComputeFileSha256Cancellable(fs, ct);
            return string.Equals(actualSha, snap.Sha256.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// P1-01: 上書き承認確認とバックアップ確認を統合し、最新の確認結果(NotFound / Exists)を正確に反映する共通コア。
    /// ・バックアップ確認で NotFound を検出した場合は古い Exists を返さず、個別上書き承認も即座に無効化する
    /// ・承認時 NotFound -> バックアップ確認時 Exists になった場合は再承認（および必要時の再バックアップ確認）を行う
    /// </summary>
    internal static async Task<RemoteFileExistence> EvaluateBeforeCommitSwapCoreAsync(
        Func<CancellationToken, Task<(bool Proceed, RemoteFileExistence ObservedExistence)>> confirmOverwriteAsync,
        Func<CancellationToken, Task<RemoteFileExistence?>>? verifyOrRebackupAsync,
        Action invalidateIndividualApproval,
        Func<bool> isSkipAllSet,
        CancellationToken ct)
    {
        var (proceed, observed) = await confirmOverwriteAsync(ct);
        if (!proceed)
        {
            throw new UploadSkippedByUserException(isSkipAllSet());
        }
        if (observed == RemoteFileExistence.NotFound)
        {
            invalidateIndividualApproval();
        }

        if (verifyOrRebackupAsync != null)
        {
            var backupObserved = await verifyOrRebackupAsync(ct);
            if (backupObserved.HasValue)
            {
                if (backupObserved.Value == RemoteFileExistence.NotFound)
                {
                    // P1-01: 最新のバックアップ確認で NotFound を検出 -> 古い Exists を引き継がず個別承認を無効化
                    invalidateIndividualApproval();
                    return RemoteFileExistence.NotFound;
                }

                if (backupObserved.Value == RemoteFileExistence.Exists)
                {
                    if (observed == RemoteFileExistence.NotFound)
                    {
                        // 承認確認時は不在だったがバックアップ確認時に既存ファイルが出現 -> 必ず再承認を実行
                        var (reProceed, reObserved) = await confirmOverwriteAsync(ct);
                        if (!reProceed)
                        {
                            throw new UploadSkippedByUserException(isSkipAllSet());
                        }
                        if (reObserved == RemoteFileExistence.NotFound)
                        {
                            invalidateIndividualApproval();
                            return RemoteFileExistence.NotFound;
                        }
                        // 再承認ダイアログ表示中にサーバー側が変更・消失していないかバックアップ側も再確認
                        var reBackupObserved = await verifyOrRebackupAsync(ct);
                        if (reBackupObserved == RemoteFileExistence.NotFound)
                        {
                            invalidateIndividualApproval();
                            return RemoteFileExistence.NotFound;
                        }
                        return reBackupObserved ?? reObserved;
                    }
                    observed = RemoteFileExistence.Exists;
                }
            }
        }

        return observed;
    }

    private static async Task<(RemoteFileExistence Existence, long VerifiedSize)?> VerifyOrRebackupBeforeOverwriteAsync(
        IRemoteStorageClient client,
        string remotePath,
        UploadBackupSummary backupSummary,
        FtpConnectionInfo connInfo,
        string remoteBaseDir,
        Action<string> log,
        CancellationToken ct)
    {
        if (!backupSummary.Enabled) return null;
        var snapshots = backupSummary.Snapshots ?? new ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);
        var snap = snapshots.TryGetValue(remotePath, out var foundSnap)
            ? foundSnap
            : new BackupFileSnapshot(remotePath, RemoteExisted: false, -1, DateTime.MinValue, "", "", "", false);

        var currentExistence = await CheckRemoteFileExistsThreeStateAsync(client, remotePath, ct);
        if (currentExistence == RemoteFileExistence.DirectoryConflict)
        {
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"アップロード先に同名のディレクトリが存在するため再バックアップ・上書きできません: {remotePath}");
        }
        if (currentExistence == RemoteFileExistence.Unknown)
        {
            throw new IOException($"上書き直前のファイル存在再確認が失敗しました（安全のため中断）: {remotePath}");
        }
        if (currentExistence == RemoteFileExistence.NotFound) return (RemoteFileExistence.NotFound, -1L);

        long curSize = -1;
        DateTime curModUtc = DateTime.MinValue;
        try { curSize = await client.GetFileSizeAsync(remotePath, ct); } catch { }
        try { curModUtc = await client.GetModifiedTimeUtcAsync(remotePath, ct); } catch { }

        // P2-07 / P2-08: リモート変更・メタデータ欠落に加え、ローカルバックアップ実ファイルの消失・アクセス不能・サイズ不一致も再退避トリガーとする
        bool localBackupIntact = IsExistingLocalBackupFileIntact(snap);
        bool metadataIncomplete = curSize < 0 || curModUtc <= DateTime.MinValue ||
                                  snap.RemoteSize < 0 || snap.RemoteModifiedUtc <= DateTime.MinValue;
        bool changed = !snap.RemoteExisted ||
            !localBackupIntact ||
            metadataIncomplete ||
            curSize != snap.RemoteSize ||
            curModUtc != snap.RemoteModifiedUtc;

        if (!changed) return (RemoteFileExistence.Exists, curSize >= 0 ? curSize : snap.RemoteSize);

        if (!localBackupIntact && snap.RemoteExisted)
        {
            log($"[バックアップ再検証] 事前バックアップファイル({snap.BackupLocalPath})が確認できないため上書き前に再退避します: {remotePath}");
        }

        if (string.IsNullOrWhiteSpace(backupSummary.SnapshotDirectory))
        {
            throw new IOException($"バックアップ後にリモート側でファイル変更を検知しましたが退避先が未確定です: {remotePath}");
        }

        string filesDir = string.IsNullOrWhiteSpace(backupSummary.FilesDirectory)
            ? Path.Combine(backupSummary.SnapshotDirectory, "files")
            : backupSummary.FilesDirectory;
        object syncRoot = backupSummary.ManifestSyncRoot ?? new object();

        // P1-04 / P2-02: 最初のバックアップと共通の衝突管理セット(UsedBackupLocalPaths)およびフォルダマッパー(DirectoryMapper)を使い、
        // フォルダ階層分離とファイル名一意性の双方を維持して再退避する
        string rebackupDest;
        lock (syncRoot)
        {
            var usedSet = backupSummary.UsedBackupLocalPaths ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var dirMapper = backupSummary.DirectoryMapper ?? new RemoteDirectoryLocalPathMapper(filesDir);
            string? suffixTag = snap.RemoteExisted ? $".before_overwrite_{DateTime.Now:HHmmss_fff}" : null;
            rebackupDest = BuildUniqueBackupDestinationPath(filesDir, remotePath, dirMapper, usedSet, log, out _, suffixTag);
        }

        ValidateNoReparsePointInPathHierarchy(backupSummary.SnapshotDirectory, rebackupDest);
        string? rebackupDir = Path.GetDirectoryName(rebackupDest);
        if (!string.IsNullOrEmpty(rebackupDir))
        {
            Directory.CreateDirectory(rebackupDir);
            ValidateNoReparsePointInPathHierarchy(backupSummary.SnapshotDirectory, rebackupDir);
        }

        string tmpPath = BuildIndependentLocalTempPath(rebackupDest);
        try
        {
            var st = await client.DownloadFileAsync(tmpPath, remotePath, null, ct);
            if (st != FtpStatus.Success)
            {
                throw new IOException($"上書き直前の変更検知に伴う再バックアップに失敗しました ({st}): {remotePath}");
            }

            long downloadedBytes = new FileInfo(tmpPath).Length;
            if (curSize >= 0 && downloadedBytes != curSize)
            {
                throw new IOException($"再バックアップサイズ不一致を検知しました (サーバー: {curSize} / 取得: {downloadedBytes}): {remotePath}");
            }

            // P1-02: 再バックアップのダウンロード前後にリモートメタデータを再照合し、バックアップ中の変更を検知する
            long afterSize = await TryGetVerifiedRemoteFileSizeAsync(client, remotePath, ct);
            if (afterSize < -1)
            {
                throw new IOException($"再バックアップ直後の確認で対象を通常ファイルとして確認できませんでした (code={afterSize}): {remotePath}");
            }
            DateTime afterModUtc = DateTime.MinValue;
            try { afterModUtc = await client.GetModifiedTimeUtcAsync(remotePath, ct); } catch { }

            if (curSize >= 0 && afterSize >= 0 && afterSize != curSize)
            {
                throw new IOException($"再バックアップ中にリモートファイルのサイズが変化しました ({curSize} B -> {afterSize} B): {remotePath}");
            }
            if (afterSize >= 0 && downloadedBytes != afterSize)
            {
                throw new IOException($"再バックアップ取得サイズとダウンロード後のリモートサイズが一致しません (取得: {downloadedBytes} B / 後確認: {afterSize} B): {remotePath}");
            }
            if (curModUtc > DateTime.MinValue && afterModUtc > DateTime.MinValue && afterModUtc != curModUtc)
            {
                throw new IOException($"再バックアップ中にリモートファイルの更新日時が変化しました: {remotePath}");
            }
            long verifiedBackupSize = afterSize >= 0 ? afterSize : (curSize >= 0 ? curSize : downloadedBytes);
            DateTime verifiedBackupModUtc = afterModUtc > DateTime.MinValue ? afterModUtc : curModUtc;

            ValidateNoReparsePointInPathHierarchy(backupSummary.SnapshotDirectory, rebackupDest);
            File.Move(tmpPath, rebackupDest, overwrite: true);
            string sha = ComputeFileSha256Strict(rebackupDest);
            string relPath = Path.GetRelativePath(backupSummary.SnapshotDirectory, rebackupDest).Replace('\\', '/');

            // P1-05: メモリ上の Snapshots は manifest.json の永続保存に成功した後にのみ確定する（保存失敗後の再試行による突破を遮断）
            var candidateSnap = new BackupFileSnapshot(
                RemotePath: remotePath,
                RemoteExisted: true,
                RemoteSize: verifiedBackupSize,
                RemoteModifiedUtc: verifiedBackupModUtc,
                BackupLocalPath: rebackupDest,
                RelativeBackupPath: relPath,
                Sha256: sha,
                RenamedForWindows: true,
                WasRebackedUpBeforeUpload: true);

            WriteBackupManifestStrict(
                backupSummary.SnapshotDirectory,
                connInfo,
                connInfo.Host,
                remoteBaseDir,
                snapshots,
                syncRoot,
                pendingCommitEntry: candidateSnap);
            log($"[変更検知・再退避] 上書き直前にサーバー側変更を検知し再退避しました: {remotePath} -> {relPath}");
            return (RemoteFileExistence.Exists, verifiedBackupSize);
        }
        catch
        {
            TryDeleteFile(tmpPath);
            throw;
        }
    }
    internal static async Task VerifyAndBackupStagedOldBeforeFinalSwapAsync(
        IRemoteStorageClient client,
        string stagedOldRemotePath,
        string originalRemotePath,
        long expectedStagedSize,
        UploadBackupSummary backupSummary,
        FtpConnectionInfo connInfo,
        string remoteBaseDir,
        Action<string> log,
        CancellationToken ct)
    {
        if (!backupSummary.Enabled) return;
        if (string.IsNullOrWhiteSpace(backupSummary.SnapshotDirectory))
        {
            throw new IOException($"上書き直前の退避先フォルダが未確定のため中止しました: {originalRemotePath}");
        }

        var snapshots = backupSummary.Snapshots ?? new ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);
        snapshots.TryGetValue(originalRemotePath, out var existingSnap);

        // P2-04 (v1.2.1): サーバー側が SHA-256 照会 (HASH SHA-256 / XSHA256) に対応しており、
        // 隔離済み直前版 (stagedOldRemotePath) の SHA-256 が再計算検証済みのローカル退避ファイルと完全一致する場合は、
        // 同一内容の再ダウンロードを省略して即座に切替へ進み、公開ファイルの不在時間を最小化する。
        // （サイズ・時刻一致のみでは絶対に省略せず、必ず SHA-256 内容一致を条件とする）
        if (existingSnap != null &&
            existingSnap.RemoteExisted &&
            !string.IsNullOrWhiteSpace(existingSnap.Sha256) &&
            IsExistingLocalBackupFileIntact(existingSnap))
        {
            string? remoteStagedSha = null;
            try
            {
                remoteStagedSha = await client.TryGetRemoteFileSha256Async(stagedOldRemotePath, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch { }

            if (!string.IsNullOrWhiteSpace(remoteStagedSha) &&
                string.Equals(remoteStagedSha.Trim(), existingSnap.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                // P1-01 (v1.2.2): サーバー側 SHA-256 の応答待機中にローカル退避ファイルが変更・削除・読取不能になっていないか
                // 応答受信直後にも再検証し、不整合があれば再転送省略を取り消して直前版を確実に再退避する。
                if (IsExistingLocalBackupFileIntact(existingSnap))
                {
                    log($"[直前版SHA-256一致] サーバー側 SHA-256 ({remoteStagedSha[..12]}...) とローカル退避ファイルが一致したため再転送を省略して切替します: {originalRemotePath}");
                    return;
                }
                log($"[直前版SHA-256再検証] 応答待機中にローカル退避ファイル ({existingSnap.BackupLocalPath}) の変更または消失を検知したため再退避します: {originalRemotePath}");
            }
        }

        string filesDir = string.IsNullOrWhiteSpace(backupSummary.FilesDirectory)
            ? Path.Combine(backupSummary.SnapshotDirectory, "files")
            : backupSummary.FilesDirectory;
        Directory.CreateDirectory(filesDir);
        ValidateNoReparsePointInPathHierarchy(backupSummary.SnapshotDirectory, filesDir);

        string probeTmpPath = Path.Combine(filesDir, $".ftpdx_bkverify_{Guid.NewGuid():N}.tmp");
        try
        {
            var st = await client.DownloadFileAsync(probeTmpPath, stagedOldRemotePath, null, ct);
            if (st != FtpStatus.Success)
            {
                throw new IOException($"上書き直前版 ({stagedOldRemotePath}) の退避取得に失敗しました ({st}): {originalRemotePath}");
            }

            long downloadedBytes = new FileInfo(probeTmpPath).Length;
            if (expectedStagedSize >= 0 && downloadedBytes != expectedStagedSize)
            {
                throw new IOException($"上書き直前版の退避サイズ不一致を検知しました (期待: {expectedStagedSize} B / 取得: {downloadedBytes} B): {originalRemotePath}");
            }

            string liveSha = ComputeFileSha256Strict(probeTmpPath);

            if (existingSnap != null &&
                existingSnap.RemoteExisted &&
                string.Equals(existingSnap.Sha256, liveSha, StringComparison.OrdinalIgnoreCase) &&
                IsExistingLocalBackupFileIntact(existingSnap))
            {
                TryDeleteFile(probeTmpPath);
                return;
            }

            object syncRoot = backupSummary.ManifestSyncRoot ?? new object();
            string rebackupDest;
            lock (syncRoot)
            {
                var usedSet = backupSummary.UsedBackupLocalPaths ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var dirMapper = backupSummary.DirectoryMapper ?? new RemoteDirectoryLocalPathMapper(filesDir);
                string suffixTag = $".before_overwrite_{DateTime.Now:HHmmss_fff}";
                rebackupDest = BuildUniqueBackupDestinationPath(filesDir, originalRemotePath, dirMapper, usedSet, log, out _, suffixTag);
            }

            ValidateNoReparsePointInPathHierarchy(backupSummary.SnapshotDirectory, rebackupDest);
            string? rebackupDir = Path.GetDirectoryName(rebackupDest);
            if (!string.IsNullOrEmpty(rebackupDir))
            {
                Directory.CreateDirectory(rebackupDir);
                ValidateNoReparsePointInPathHierarchy(backupSummary.SnapshotDirectory, rebackupDir);
            }

            File.Move(probeTmpPath, rebackupDest, overwrite: true);
            string persistedSha = ComputeFileSha256Strict(rebackupDest);
            if (!string.Equals(persistedSha, liveSha, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException($"再退避後のローカルファイル SHA-256 照合に失敗しました: {rebackupDest}");
            }

            DateTime stagedModUtc = DateTime.MinValue;
            try { stagedModUtc = await client.GetModifiedTimeUtcAsync(stagedOldRemotePath, ct); } catch { }
            if (stagedModUtc <= DateTime.MinValue && existingSnap != null)
            {
                stagedModUtc = existingSnap.RemoteModifiedUtc;
            }

            string relPath = Path.GetRelativePath(backupSummary.SnapshotDirectory, rebackupDest).Replace('\\', '/');
            var candidateSnap = new BackupFileSnapshot(
                RemotePath: originalRemotePath,
                RemoteExisted: true,
                RemoteSize: downloadedBytes,
                RemoteModifiedUtc: stagedModUtc,
                BackupLocalPath: rebackupDest,
                RelativeBackupPath: relPath,
                Sha256: persistedSha,
                RenamedForWindows: true,
                WasRebackedUpBeforeUpload: true);

            WriteBackupManifestStrict(
                backupSummary.SnapshotDirectory,
                connInfo,
                connInfo.Host,
                remoteBaseDir,
                snapshots,
                syncRoot,
                pendingCommitEntry: candidateSnap);

            log($"[直前版内容退避] 上書き直前の最新内容 (SHA-256={persistedSha[..12]}..., {downloadedBytes:N0} B) を退避しました: {originalRemotePath} -> {relPath}");
        }
        catch
        {
            TryDeleteFile(probeTmpPath);
            throw;
        }
    }


    internal enum JobLifecycleState
    {
        Pending,
        InProgress,
        Completed,
        Skipped,
        Failed,
        Canceled
    }

    internal static bool[] CaptureInitialNonOverwriteFlags(IReadOnlyList<TransferJob> jobs)
    {
        var flags = new bool[jobs.Count];
        for (int i = 0; i < jobs.Count; i++)
        {
            if (!jobs[i].IsUpload)
            {
                flags[i] = jobs[i].RequireNonOverwriteOnRetry || !File.Exists(jobs[i].LocalPath);
            }
        }
        return flags;
    }

    /// <summary>
    /// P1-01 / P2-01 (v0.7.32): ダウンロード開始時点の非上書き保護フラグ(RequireNonOverwriteAtStart)と
    /// パス別の開始時実在スナップショット(PreexistingLocalPathsPerJob)を単一パスで一括確定する。
    /// 同一パスに対して File.Exists を二重実行しないため、所有権ストレージ読込中に出現した外部ファイルが
    /// 「開始時から存在していたファイル」と誤登録される矛盾を構造的に排除する。
    /// </summary>
    internal static (bool[] RequireNonOverwriteAtStart, HashSet<string>?[] PreexistingLocalPathsPerJob) CaptureInitialDownloadStartState(
        IReadOnlyList<TransferJob> jobs,
        string resourceKey,
        DownloadOwnershipIndex? ownershipIndex,
        FtpConnectionInfo? connInfo = null)
    {
        var flags = new bool[jobs.Count];
        var preexisting = new HashSet<string>?[jobs.Count];

        for (int i = 0; i < jobs.Count; i++)
        {
            var job = jobs[i];
            if (job.IsUpload) continue;

            string? normJobLocal = !string.IsNullOrWhiteSpace(job.LocalPath)
                ? DownloadPathOwnershipMap.NormalizeLocalKey(job.LocalPath)
                : null;
            bool jobLocalExisted = !job.RequireNonOverwriteOnRetry &&
                                   !string.IsNullOrWhiteSpace(job.LocalPath) &&
                                   File.Exists(job.LocalPath);
            flags[i] = !jobLocalExisted;

            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (jobLocalExisted && normJobLocal != null)
            {
                set.Add(normJobLocal);
            }

            if (ownershipIndex != null && !string.IsNullOrWhiteSpace(resourceKey))
            {
                string effectiveRemote = connInfo != null ? ToCanonicalRemotePath(connInfo, job.RemotePath) : job.RemotePath;
                string expectedSourceKey = DownloadPathOwnershipMap.BuildSourceKey(resourceKey, effectiveRemote);
                var prevPaths = ownershipIndex.GetConfirmedPathsForSource(expectedSourceKey);
                if (prevPaths != null)
                {
                    string? jobDir = Path.GetDirectoryName(job.LocalPath);
                    string? normJobDir = !string.IsNullOrEmpty(jobDir)
                        ? DownloadPathOwnershipMap.NormalizeLocalKey(jobDir)
                        : null;

                    foreach (string prevPath in prevPaths)
                    {
                        // 元の保存先候補(job.LocalPath)は既に単一判定済みのため、2回目の File.Exists は絶対に実行しない
                        if (normJobLocal != null &&
                            string.Equals(prevPath, normJobLocal, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (File.Exists(prevPath))
                        {
                            set.Add(prevPath);
                            continue;
                        }

                        if (!string.IsNullOrEmpty(jobDir) && normJobDir != null)
                        {
                            string? rawParent = Path.GetDirectoryName(prevPath);
                            if (!string.IsNullOrEmpty(rawParent) &&
                                string.Equals(DownloadPathOwnershipMap.NormalizeLocalKey(rawParent), normJobDir, StringComparison.OrdinalIgnoreCase))
                            {
                                string projected = Path.Combine(jobDir, Path.GetFileName(prevPath));
                                string normProjected = DownloadPathOwnershipMap.NormalizeLocalKey(projected);
                                if (normJobLocal != null &&
                                    string.Equals(normProjected, normJobLocal, StringComparison.OrdinalIgnoreCase))
                                {
                                    continue;
                                }
                                if (File.Exists(projected))
                                {
                                    set.Add(prevPath);
                                    set.Add(normProjected);
                                }
                            }
                        }
                    }
                }
            }

            preexisting[i] = set;
        }

        return (flags, preexisting);
    }

    /// <summary>
    /// P2-01 / P1-01 (v0.7.32): 各ダウンロードジョブについて、転送開始時点に既に実在していたローカル保存先
    /// （対象パス本体＋所有権マップ上の同一リモートソース確定済み保存先）をパス単位でスナップショット保持する。
    /// 既存の初回非上書きフラグ(requireNonOverwriteAtStart)が渡された場合、初回不存在が確定済みの対象パスを
    /// 2回目の確認で実在扱いへ上書きすることを禁止する。
    /// </summary>
    internal static HashSet<string>?[] CaptureInitialPreexistingLocalPathsPerJob(
        IReadOnlyList<TransferJob> jobs,
        string resourceKey,
        DownloadOwnershipIndex? ownershipIndex,
        bool[]? requireNonOverwriteAtStart = null)
    {
        if (requireNonOverwriteAtStart == null)
        {
            return CaptureInitialDownloadStartState(jobs, resourceKey, ownershipIndex).PreexistingLocalPathsPerJob;
        }

        var normalizedJobs = new List<TransferJob>(jobs.Count);
        for (int i = 0; i < jobs.Count; i++)
        {
            var j = jobs[i];
            if (!j.IsUpload && i < requireNonOverwriteAtStart.Length && requireNonOverwriteAtStart[i] && !j.RequireNonOverwriteOnRetry)
            {
                normalizedJobs.Add(j with { RequireNonOverwriteOnRetry = true });
            }
            else
            {
                normalizedJobs.Add(j);
            }
        }
        return CaptureInitialDownloadStartState(normalizedJobs, resourceKey, ownershipIndex).PreexistingLocalPathsPerJob;
    }

    internal static int CollectUnfinishedJobsWithSafetyFlags(
        IReadOnlyList<TransferJob> jobs,
        IDictionary<int, JobLifecycleState> jobStates,
        bool[] requireNonOverwriteAtStart,
        bool wasCanceled,
        bool authFailed,
        int activeWorkersCount,
        string siteKey,
        FtpConnectionInfo connInfo,
        string sessionId,
        List<FailedTransferItem> canceledItems,
        ConcurrentBag<FailedTransferItem> failures,
        bool securityRejected = false,
        string? fatalAbortReason = null,
        int unexpectedExceptionCount = 0)
    {
        int newlyFailed = 0;
        for (int i = 0; i < jobs.Count; i++)
        {
            var st = jobStates[i];
            if (st is JobLifecycleState.Pending or JobLifecycleState.InProgress)
            {
                var protectedJob = (!jobs[i].IsUpload && requireNonOverwriteAtStart[i] && !jobs[i].RequireNonOverwriteOnRetry)
                    ? jobs[i] with { RequireNonOverwriteOnRetry = true }
                    : jobs[i];

                if (wasCanceled)
                {
                    string reason = st == JobLifecycleState.InProgress
                        ? "キャンセルにより転送中断（未完了）"
                        : "キャンセルにより未実行";
                    jobStates[i] = JobLifecycleState.Canceled;
                    canceledItems.Add(new FailedTransferItem(
                        protectedJob,
                        reason,
                        DateTime.Now,
                        siteKey,
                        connInfo.Host,
                        connInfo.Port,
                        connInfo.User,
                        sessionId,
                        IsCanceledIncomplete: true));
                }
                else
                {
                    string reason;
                    if (authFailed)
                    {
                        reason = "530: 認証エラーのため転送中止";
                    }
                    else if (securityRejected)
                    {
                        reason = !string.IsNullOrWhiteSpace(fatalAbortReason)
                            ? $"セキュリティ検証拒否のため安全停止: {fatalAbortReason}"
                            : "セキュリティ検証拒否のため安全停止";
                    }
                    else if (unexpectedExceptionCount > 0)
                    {
                        reason = !string.IsNullOrWhiteSpace(fatalAbortReason)
                            ? $"ワーカー異常終了のため転送中断: {fatalAbortReason}"
                            : "ワーカー異常終了のため転送中断";
                    }
                    else if (!string.IsNullOrWhiteSpace(fatalAbortReason))
                    {
                        reason = fatalAbortReason;
                    }
                    else if (activeWorkersCount == 0)
                    {
                        reason = "サーバーへのワーカー接続を確立できませんでした";
                    }
                    else
                    {
                        reason = "転送中断のため未完了";
                    }
                    jobStates[i] = JobLifecycleState.Failed;
                    newlyFailed++;
                    failures.Add(new FailedTransferItem(
                        protectedJob,
                        reason,
                        DateTime.Now,
                        siteKey,
                        connInfo.Host,
                        connInfo.Port,
                        connInfo.User,
                        sessionId));
                }
            }
        }
        return newlyFailed;
    }

    /// <summary>
    /// P2-01 (v1.7.2): 事前スキャン用の複数並列接続を所有権一元管理で確立するコア。
    /// ・接続に成功した直後に排他ロック配下の所有リストへ即登録し、キャンセル／全失敗時は全タスクの完了を待ったうえで
    ///   既に成功していた接続および遅延完了した接続を 100% 漏れなく Dispose する。
    /// </summary>
    internal static async Task<List<TClient>> ConnectPreScanClientsParallelCoreAsync<TClient>(
        int desiredWorkers,
        int staggerMs,
        Func<int, CancellationToken, Task<TClient>> connectOneAsync,
        Func<TClient, ValueTask> disposeOneAsync,
        CancellationToken ct)
    {
        int count = Math.Max(1, desiredWorkers);
        var sync = new object();
        var owned = new List<TClient>(count);
        bool cleanupStarted = false;
        Exception? firstNonCancelError = null;
        int canceledObserved = 0;

        var tasks = Enumerable.Range(0, count).Select(async wi =>
        {
            try
            {
                if (wi > 0 && staggerMs > 0)
                {
                    await Task.Delay(wi * staggerMs, ct);
                }
                ct.ThrowIfCancellationRequested();
                TClient client = await connectOneAsync(wi, ct);

                bool disposeImmediately = false;
                lock (sync)
                {
                    if (cleanupStarted || ct.IsCancellationRequested)
                    {
                        disposeImmediately = true;
                    }
                    else
                    {
                        owned.Add(client);
                    }
                }
                if (disposeImmediately)
                {
                    try { await disposeOneAsync(client); } catch { }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                Interlocked.Exchange(ref canceledObserved, 1);
            }
            catch (Exception ex)
            {
                lock (sync)
                {
                    firstNonCancelError ??= ex;
                }
            }
        }).ToArray();

        await Task.WhenAll(tasks);

        if (ct.IsCancellationRequested || Volatile.Read(ref canceledObserved) != 0)
        {
            List<TClient> toDispose;
            lock (sync)
            {
                cleanupStarted = true;
                toDispose = new List<TClient>(owned);
                owned.Clear();
            }
            foreach (var c in toDispose)
            {
                try { await disposeOneAsync(c); } catch { }
            }
            ct.ThrowIfCancellationRequested();
            throw new OperationCanceledException("事前スキャンの接続確立がキャンセルされました。");
        }

        if (owned.Count == 0 && firstNonCancelError != null)
        {
            throw firstNonCancelError;
        }
        return owned;
    }

    private static async Task<UploadBatchOptimizationContext?> PrepareUploadBatchOptimizationPreScanAsync(
        IReadOnlyList<TransferJob> uploadJobs,
        FtpConnectionInfo connInfo,
        FtpProfile? profile,
        FtpEncryptionMode? lockedEnc,
        Action<string> log,
        CancellationToken ct,
        int maxParallelPreScanWorkers = 4)
    {
        if (uploadJobs.Count <= 1 || connInfo.Encryption.IsS3()) return null;
        var optCtx = new UploadBatchOptimizationContext();
        var orderedDirs = UploadBatchOptimizationContext.ExtractOrderedUniqueParentDirectories(uploadJobs);
        var directDirs = UploadBatchOptimizationContext.ExtractDirectParentDirectories(uploadJobs);
        if (directDirs.Contains("/") && !orderedDirs.Contains("/")) orderedDirs.Insert(0, "/");
        if (orderedDirs.Count == 0) return optCtx;

        // v1.7.0: 親フォルダが 4 件以上あるバッチでは最大 4 並列で深さ階層別 PreScan を実行し、
        // 81 フォルダ直列 31.2s のような事前スキャン待ち時間を大幅短縮（接続失敗時は残余接続または単一接続へ安全フォールバック）
        int desiredWorkers = orderedDirs.Count >= 4 ? Math.Clamp(maxParallelPreScanWorkers, 1, 4) : 1;
        var scanClients = new List<IRemoteStorageClient>(desiredWorkers);
        var ftpMlstFlags = new List<bool>(desiredWorkers);
        try
        {
            // P2-01 (v1.7.2): 接続成功時点で所有権を一元管理し、途中キャンセル・例外でも成功済み全接続を 100% 確実に解放する
            var connectedPairs = await ConnectPreScanClientsParallelCoreAsync<(IRemoteStorageClient Client, bool Mlst)>(
                desiredWorkers,
                staggerMs: 50,
                connectOneAsync: async (wi, token) =>
                {
                    IRemoteStorageClient? c = null;
                    try
                    {
                        c = CreateClient(connInfo);
                        await ConnectClientAsync(c, connInfo, profile, token, lockedEnc);
                        bool mlst = false;
                        if (connInfo.Encryption.IsFtpFamily() && c is FtpRemoteStorageClient ftpScanClient)
                        {
                            try { mlst = ftpScanClient.InnerClient.HasFeature(FtpCapability.MLST); } catch { }
                        }
                        return (c, mlst);
                    }
                    catch
                    {
                        if (c != null) try { await c.DisposeAsync(); } catch { }
                        throw;
                    }
                },
                disposeOneAsync: pair => pair.Client.DisposeAsync(),
                ct);

            foreach (var pair in connectedPairs)
            {
                scanClients.Add(pair.Client);
                ftpMlstFlags.Add(pair.Mlst);
            }

            if (scanClients.Count == 0) return optCtx;

            await optCtx.PreScanParentDirectoriesParallelByDepthCoreAsync(
                orderedDirs,
                scanClients.Count,
                async (workerIdx, dir, token) =>
                {
                    int idx = workerIdx % scanClients.Count;
                    var scanClient = scanClients[idx];
                    bool ftpSupportsMlst = ftpMlstFlags[idx];
                    if (scanClient is FtpRemoteStorageClient ftpClient)
                    {
                        try
                        {
                            var (items, usedPlainFallback) = await GetFtpListingForExistenceCheckAsync(ftpClient.InnerClient, dir, ftpSupportsMlst, token);
                            return (true, false, items, ftpSupportsMlst && !usedPlainFallback);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                        catch (Exception ex)
                        {
                            var cat = ClassifyFtpListingException(ex);
                            if (cat == FtpListingResponseCategory.EmptyDirectory)
                            {
                                bool dirEx = false;
                                try { dirEx = await ftpClient.DirectoryExistsAsync(dir, token); } catch { }
                                if (dirEx) return (true, false, Array.Empty<FtpListItem>(), true);
                            }
                            if (cat == FtpListingResponseCategory.PathNotFound && dir != "/")
                            {
                                var strictDir = await CheckRemoteDirectoryExistsStrictlyFtpAsync(ftpClient.InnerClient, dir, token);
                                if (strictDir == RemoteDirectoryExistence.NotFound)
                                    return (false, true, Array.Empty<FtpListItem>(), true);
                            }
                            return (false, false, Array.Empty<FtpListItem>(), false);
                        }
                    }
                    else
                    {
                        var dirState = await scanClient.CheckDirectoryExistsStrictlyAsync(dir, token);
                        if (dirState == RemoteDirectoryExistence.NotFound)
                            return (false, true, Array.Empty<FtpListItem>(), true);
                        if (dirState != RemoteDirectoryExistence.DirectoryExists)
                            return (false, false, Array.Empty<FtpListItem>(), false);
                        var items = await scanClient.GetListingAllEntriesStrictAsync(dir, null, token);
                        return (true, false, items, true);
                    }
                },
                ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { log($"[高速化・事前スキャンフォールバック] 通常検証モードで継続します ({ex.Message})"); }
        finally
        {
            foreach (var c in scanClients)
            {
                try { await c.DisposeAsync(); } catch { }
            }
        }
        return optCtx;
    }

    private static async Task PreCreateMissingUploadDirectoriesAsync(
        IReadOnlyList<TransferJob> uploadJobs,
        UploadBatchOptimizationContext optCtx,
        FtpConnectionInfo connInfo,
        FtpProfile? profile,
        FtpEncryptionMode? lockedEnc,
        Action<string> log,
        CancellationToken ct)
    {
        if (connInfo.Encryption.IsS3()) return;
        var orderedDirs = UploadBatchOptimizationContext.ExtractOrderedUniqueParentDirectories(uploadJobs);
        var toCreate = orderedDirs.Where(d => d != "/" && !optCtx.IsDirectoryEnsured(d) && optCtx.TryGetCachedDirectory(d, out var s) && !s.DirectoryExists).ToList();
        if (toCreate.Count == 0) return;

        IRemoteStorageClient? mkdirClient = null;
        try
        {
            mkdirClient = CreateClient(connInfo);
            await ConnectClientAsync(mkdirClient, connInfo, profile, ct, lockedEnc);
            int created = await optCtx.PreCreateMissingDirectoriesCoreAsync(
                toCreate,
                (dir, token) => mkdirClient.CreateDirectoryAsync(dir, force: true, token),
                ct);
            if (created > 0)
            {
                log($"[高速化・フォルダ事前一括作成] 新規フォルダ {created:N0} 件を事前作成しました（ワーカー競合・重複確認を削減）");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { log($"[フォルダ事前作成フォールバック] 個別作成へ切り替えて継続します ({ex.Message})"); }
        finally { if (mkdirClient != null) try { await mkdirClient.DisposeAsync(); } catch { } }
    }

    internal static TransferResult BuildPreTransferCanceledResult(
        IReadOnlyList<TransferJob> jobs,
        IReadOnlyList<FailedTransferItem>? priorScanErrors,
        UploadBackupSummary? backupSummary,
        string cancelReason,
        string siteKey,
        FtpConnectionInfo connInfo,
        string sessionId,
        IReadOnlyDictionary<TransferPhaseKind, TimeSpan>? priorPhaseDurations = null,
        bool enableAutoTurbo = false,
        TransferSessionClock? sessionClock = null)
    {
        bool[] preCancelFlags = CaptureInitialNonOverwriteFlags(jobs);
        var canceledAll = jobs.Select((j, idx) =>
        {
            var safeJob = (!j.IsUpload && preCancelFlags[idx] && !j.RequireNonOverwriteOnRetry)
                ? j with { RequireNonOverwriteOnRetry = true }
                : j;
            return new FailedTransferItem(
                safeJob,
                cancelReason,
                DateTime.Now,
                siteKey,
                connInfo.Host,
                connInfo.Port,
                connInfo.User,
                sessionId,
                IsCanceledIncomplete: true);
        }).ToList();
        var errs = priorScanErrors != null ? new List<FailedTransferItem>(priorScanErrors) : new List<FailedTransferItem>();
        var cancelMon = new TransferPerformanceMonitor(
            protocolName: connInfo.Encryption.ToString(),
            direction: jobs.All(j => j.IsUpload) ? "Upload" : (jobs.All(j => !j.IsUpload) ? "Download" : "Mixed"),
            autoTurboEnabled: enableAutoTurbo,
            backupEnabled: backupSummary is { Enabled: true },
            totalJobs: jobs.Count,
            initialWorkers: TransferConcurrencyPolicy.DefaultWorkers,
            elapsedProvider: sessionClock == null ? () => TimeSpan.Zero : null,
            sessionClock: sessionClock);
        cancelMon.AddPriorPhaseDurations(priorPhaseDurations);
        var cancelReport = cancelMon.BuildFinalReport(
            finalTargetWorkers: TransferConcurrencyPolicy.DefaultWorkers,
            completedOverride: 0,
            skippedOverride: 0,
            failedOverride: 0,
            transferredBytesOverride: 0,
            maxActiveWorkersOverride: 0,
            canceledOverride: canceledAll.Count,
            scanErrorCount: errs.Count,
            backupPerformanceReport: backupSummary?.PerformanceReport);
        return new TransferResult(
            Completed: 0,
            Skipped: 0,
            Failed: errs.Count,
            WasCanceled: true,
            AuthFailed: false,
            Failures: errs,
            BackupSummary: backupSummary,
            CanceledCount: canceledAll.Count,
            ScanErrorCount: errs.Count,
            CanceledItems: canceledAll,
            FatalAbortReason: cancelReason,
            PerformanceReport: cancelReport);
    }

    private async Task<TransferResult> ExecuteJobsAsync(
        List<TransferJob> jobs,
        int maxConcurrency,
        bool skipSameSize,
        UploadOverwritePolicy? overwritePolicy,
        Action<string> log,
        Action<int, int, int, int, long> onProgress,
        CancellationToken ct,
        string? localBaseRootDir = null,
        UploadBackupSummary? backupSummary = null,
        string? remoteBaseForManifest = null,
        RemoteOldFileArchiveConfig? remoteArchiveConfig = null,
        bool enableAutoTurbo = false,
        UploadBatchOptimizationContext? uploadBatchOptCtx = null,
        IReadOnlyDictionary<TransferPhaseKind, TimeSpan>? priorPhaseDurations = null,
        bool deferPerformanceReportLog = false,
        int priorScanErrorCount = 0,
        TransferSessionClock? sessionClock = null)
    {
        var connInfoSnapshot = _connInfo ?? throw new InvalidOperationException("サーバーに接続してください。");
        var profileSnapshot = _negotiatedProfile;
        var lockedEnc = _establishedEncryptionMode;
        string sessionId = _activeSessionId;
        string siteKey = BuildSiteKey(connInfoSnapshot);

        int total = jobs.Count;
        onProgress(0, 0, 0, total, 0);
        if (total == 0)
        {
            var zeroMon = new TransferPerformanceMonitor(connInfoSnapshot.Encryption.ToString(), "Transfer", enableAutoTurbo, backupSummary is { Enabled: true }, 0, 1, elapsedProvider: sessionClock == null ? () => TimeSpan.Zero : null, sessionClock: sessionClock);
            zeroMon.AddPriorPhaseDurations(priorPhaseDurations);
            var zeroRep = zeroMon.BuildFinalReport(1, completedOverride: 0, skippedOverride: 0, failedOverride: 0, transferredBytesOverride: 0, maxActiveWorkersOverride: 0, scanErrorCount: priorScanErrorCount, backupPerformanceReport: backupSummary?.PerformanceReport);
            LastTransferPerformanceReport = zeroRep;
            return new TransferResult(0, 0, 0, WasCanceled: false, AuthFailed: false, new List<FailedTransferItem>(), PerformanceReport: zeroRep);
        }

        if (ct.IsCancellationRequested)
        {
            var preCancelRes = BuildPreTransferCanceledResult(jobs, null, backupSummary, "キャンセルにより未実行", siteKey, connInfoSnapshot, sessionId, priorPhaseDurations: priorPhaseDurations, enableAutoTurbo: enableAutoTurbo, sessionClock: sessionClock);
            LastTransferPerformanceReport = preCancelRes.PerformanceReport;
            return preCancelRes;
        }

        var jobStates = new ConcurrentDictionary<int, JobLifecycleState>();
        var channel = Channel.CreateUnbounded<(int Index, TransferJob Job)>(new UnboundedChannelOptions { SingleWriter = true });
        for (int i = 0; i < jobs.Count; i++)
        {
            jobStates[i] = JobLifecycleState.Pending;
            channel.Writer.TryWrite((i, jobs[i]));
        }
        channel.Writer.Complete();

        int completed = 0;
        int skipped = 0;
        int failed = 0;
        long totalBytes = 0;
        int authFailedFlag = 0;
        int skipAllUploadExistingFlag = 0;
        int userPromptCanceledFlag = 0;
        var failures = new ConcurrentBag<FailedTransferItem>();
        int protocolMaxWorkers = TransferConcurrencyPolicy.GetMaxWorkersForProtocol(connInfoSnapshot.Encryption);
        int? learnedCap = _learnedConcurrencyCache.TryGetLearnedCap(siteKey, out int cachedCap) ? cachedCap : null;
        AutoTurboConcurrencyController? turboController = enableAutoTurbo
            ? new AutoTurboConcurrencyController(connInfoSnapshot.Encryption, total, learnedSiteCap: learnedCap)
            : null;
        int fixedManualWorkers = Math.Min(Math.Clamp(maxConcurrency, 1, protocolMaxWorkers), total);

        string directionLabel = jobs.All(j => j.IsUpload) ? "Upload" : (jobs.All(j => !j.IsUpload) ? "Download" : "Mixed");
        int initialStartWorkers = turboController != null ? turboController.CurrentLimit : fixedManualWorkers;
        var perfMonitor = new TransferPerformanceMonitor(
            protocolName: connInfoSnapshot.Encryption.ToString(),
            direction: directionLabel,
            autoTurboEnabled: enableAutoTurbo,
            backupEnabled: backupSummary is { Enabled: true },
            totalJobs: total,
            initialWorkers: initialStartWorkers,
            sessionClock: sessionClock);
        perfMonitor.AddPriorPhaseDurations(priorPhaseDurations);

        var compDecision = TransferCompressionPolicy.EvaluateBatchCompression(
            EnableAutoCompression, connInfoSnapshot.Encryption, directionLabel, jobs, _siteCompressionCache, siteKey, targetWorkers: initialStartWorkers);

        FileSizeBucket estBucket = jobs.Count > 0
            ? TransferPerformanceMonitor.ClassifyFileSize(jobs.Sum(j => Math.Max(0, j.Size)) / Math.Max(1, jobs.Count))
            : FileSizeBucket.Small;
        bool confirmedCompForSite = compDecision.AttemptCompression &&
                                    _siteCompressionCache.IsConfirmedCompressionSupported(siteKey, connInfoSnapshot.Encryption);
        // P2-02 (v1.7.3): 同等並列数の有効な非圧縮実測ベースライン（MB/s・files/s・並列数）を優先参照
        double? txBaseMBps = null;
        double? txBaseFps = null;
        int? txBaseWorkers = null;
        if (_siteCompressionCache.TryGetComparableUncompressedBaseline(
                siteKey, connInfoSnapshot.Encryption, directionLabel, estBucket, initialStartWorkers, out var txCompBase))
        {
            txBaseMBps = txCompBase.MBps;
            txBaseFps = txCompBase.FilesPerSec;
            txBaseWorkers = txCompBase.Workers;
        }
        else if (_sitePerformanceProfileCache.TryGetProfile(siteKey, directionLabel, backupSummary is { Enabled: true }, estBucket, out var uncompProf, compressionActive: false) &&
                 SiteCompressionCapabilityCache.AreWorkersComparable(uncompProf.OptimalWorkers, initialStartWorkers))
        {
            txBaseMBps = uncompProf.AverageMBps;
            txBaseFps = uncompProf.AverageFilesPerSec;
            txBaseWorkers = uncompProf.OptimalWorkers;
        }

        int? learnedOptimalHint = null;
        if (turboController != null && jobs.Count > 0)
        {
            if (_sitePerformanceProfileCache.TryGetProfile(siteKey, directionLabel, backupSummary is { Enabled: true }, estBucket, out var savedProf, compressionActive: confirmedCompForSite))
            {
                learnedOptimalHint = Math.Min(savedProf.OptimalWorkers, turboController.EffectiveCeiling);
                log($"[⚡ 性能学習プロファイル参照] 前回の最適候補 {learnedOptimalHint.Value}並列 ({savedProf.AverageMBps:0.00} MB/s / {savedProf.AverageFilesPerSec:0.0} files/s) を参考に 5並列から安全加速します。");
            }
        }
        ThroughputAutoTurboOptimizer? throughputOptimizer = turboController != null
            ? ThroughputAutoTurboOptimizer.CreateForProduction(connInfoSnapshot.Encryption, learnedOptimalHint: learnedOptimalHint)
            : null;

        // P2-01..P2-05 (v1.7.5): 単調増加 CompressionEpoch 付き状態遷移通知 ＋ 現在並列数での動的ベースライン再取得
        var compTracker = new TransferCompressionRuntimeTracker(
            compDecision,
            connInfoSnapshot.Encryption,
            directionLabel,
            siteKey,
            _siteCompressionCache,
            onTelemetryChanged: tel => perfMonitor.SetCompressionTelemetry(tel),
            log: log,
            uncompressedBaselineMBps: txBaseMBps,
            uncompressedBaselineBucket: estBucket,
            uncompressedBaselineWorkers: txBaseWorkers,
            defaultBucket: estBucket,
            uncompressedBaselineFilesPerSec: txBaseFps,
            onCompressionModeTransitionChangedWithEpoch: (epoch, inProg) =>
            {
                perfMonitor.NotifyCompressionEpochChanged(epoch);
                throughputOptimizer?.NotifyCompressionModeChanged(perfMonitor.Elapsed.TotalSeconds, transitionInProgress: inProg, compressionEpoch: epoch);
            },
            dynamicUncompressedBaselineResolver: (bucket, workers) =>
            {
                if (_siteCompressionCache.TryGetComparableUncompressedBaseline(siteKey, connInfoSnapshot.Encryption, directionLabel, bucket, workers, out var dynBase))
                    return dynBase;
                if (_sitePerformanceProfileCache.TryGetProfile(siteKey, directionLabel, backupSummary is { Enabled: true }, bucket, out var dynProf, compressionActive: false) &&
                    SiteCompressionCapabilityCache.AreWorkersComparable(dynProf.OptimalWorkers, workers))
                    return new CompressionConditionBaseline(dynProf.AverageMBps, dynProf.AverageFilesPerSec, dynProf.OptimalWorkers, bucket, dynProf.MeasuredAtUtc);
                return null;
            });
        log($"[性能計測開始] 転送対象 {total:N0} ファイル ({directionLabel} / {connInfoSnapshot.Encryption})");

        var uploadJobsInBatch = jobs.Where(j => j.IsUpload).ToList();
        if (uploadJobsInBatch.Count > 1 && !connInfoSnapshot.Encryption.IsS3())
        {
            try
            {
                if (uploadBatchOptCtx == null)
                {
                    using (perfMonitor.MeasurePhase(TransferPhaseKind.ParentPreScan))
                    {
                        uploadBatchOptCtx = await PrepareUploadBatchOptimizationPreScanAsync(uploadJobsInBatch, connInfoSnapshot, profileSnapshot, lockedEnc, log, ct);
                    }
                }
                if (uploadBatchOptCtx != null)
                {
                    using (perfMonitor.MeasurePhase(TransferPhaseKind.UpfrontMkdir))
                    {
                        await PreCreateMissingUploadDirectoriesAsync(uploadJobsInBatch, uploadBatchOptCtx, connInfoSnapshot, profileSnapshot, lockedEnc, log, ct);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                int createdSoFar = uploadBatchOptCtx?.PreCreatedDirCount ?? 0;
                if (createdSoFar > 0)
                {
                    log($"[キャンセル] フォルダ事前作成中にキャンセルされました（既に作成済みの {createdSoFar:N0} フォルダおよび既存ファイルは保護・維持されます）。");
                }
                var mkdirCancelPhases = perfMonitor.SnapshotPhaseDurations();
                var mkdirCancelRes = BuildPreTransferCanceledResult(
                    jobs, null, backupSummary, "事前準備（親フォルダ確認・事前作成）キャンセルにより未実行",
                    siteKey, connInfoSnapshot, sessionId,
                    priorPhaseDurations: mkdirCancelPhases, enableAutoTurbo: enableAutoTurbo, sessionClock: sessionClock);
                if (mkdirCancelRes.PerformanceReport != null && priorScanErrorCount > 0)
                {
                    mkdirCancelRes = mkdirCancelRes with { PerformanceReport = mkdirCancelRes.PerformanceReport.WithScanErrors(priorScanErrorCount) };
                }
                LastTransferPerformanceReport = mkdirCancelRes.PerformanceReport;
                return mkdirCancelRes;
            }
        }

        if (turboController != null)
        {
            string capNote = turboController.HasLearnedCap ? $"（学習済み上限: {turboController.EffectiveCeiling}並列）" : $"（プロトコル最大: {turboController.ProtocolMax}並列）";
            log($"[⚡ Auto-Turbo 開始] {turboController.CurrentLimit}並列から開始し安全に自動最適化します {capNote}");
            AutoTurboStatusChanged?.Invoke(LocalizationManager.T(
                turboController.HasLearnedCap ? "status.auto_turbo_learned" : "status.auto_turbo_active",
                turboController.CurrentLimit));
        }

        // P1-01 / P1-04 / P2-05 (v0.7.32): ダウンロードジョブがある場合は先に所有権スナップショットを 1 回読み込み、
        // 単一スナップショット(CaptureInitialDownloadStartState)で初回非上書き保護フラグとパス別実在状態を一括確定する
        // （2回の存在確認の間に外部ファイルが出現して保護条件と矛盾する現象を防止）。
        bool hasDownloadJobs = jobs.Any(j => !j.IsUpload);
        DownloadOwnershipIndex? batchDownloadOwnershipIndex = hasDownloadJobs
            ? DownloadPathOwnershipMap.LoadSnapshotIndexStrict()
            : null;
        string batchResourceKey = hasDownloadJobs
            ? BuildResourceKey(connInfoSnapshot)
            : "";
        var (requireNonOverwriteAtStart, preexistingLocalPathsPerJob) = hasDownloadJobs
            ? CaptureInitialDownloadStartState(jobs, batchResourceKey, batchDownloadOwnershipIndex, connInfoSnapshot)
            : (new bool[jobs.Count], new HashSet<string>?[jobs.Count]);

        RemoteOldFileArchiveConfig? effectiveRemoteArchiveConfig = remoteArchiveConfig is { Enabled: true }
            ? (string.IsNullOrWhiteSpace(remoteArchiveConfig.BatchTimestampTag)
                ? remoteArchiveConfig with { BatchTimestampTag = BuildRemoteArchiveBatchTag() }
                : remoteArchiveConfig)
            : null;
        var remoteArchiveBatchContext = effectiveRemoteArchiveConfig != null
            ? new RemoteArchiveBatchContext()
            : null;

        using var overwritePromptLock = new SemaphoreSlim(1, 1);
        using var authErrorCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var poolCounters = new WorkerPoolRuntimeCounters(
            onProcessingWorkersChanged: null,
            onWorkerExited: exitedWid => compTracker.MarkWorkerExited(exitedWid),
            elapsedProvider: () => perfMonitor.Elapsed,
            onProcessingWorkersChangedSequenced: (seq, sec, proc) => perfMonitor.RecordProcessingWorkersChangedSequenced(seq, sec, proc));
        long lastLiveEmitTicks = 0;
        long lastPeriodicEvalTicks = 0;
        void EmitLivePerformanceSnapshotThrottled(bool force = false)
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            long prevTicks = Interlocked.Read(ref lastLiveEmitTicks);
            if (!force && (nowTicks - prevTicks) < TimeSpan.FromMilliseconds(350).Ticks) return;
            if (!force && Interlocked.CompareExchange(ref lastLiveEmitTicks, nowTicks, prevTicks) != prevTicks) return;

            var state = turboController == null
                ? AutoTurboPhaseState.Manual
                : (throughputOptimizer?.PhaseState ?? AutoTurboPhaseState.Measuring);
            int tgtW = turboController?.CurrentLimit ?? fixedManualWorkers;
            int actW = poolCounters.ActiveWorkers;
            int procW = poolCounters.ProcessingWorkers;
            int connW = poolCounters.ConnectingWorkers;
            int reconnW = Math.Max(poolCounters.ReconnectingWorkers, turboController?.ReconnectingWorkerCount ?? 0);
            int retireW = Math.Max(poolCounters.DisconnectingWorkers, turboController?.RetiringWorkerCount ?? 0);
            var snap = perfMonitor.CaptureLiveSnapshot(
                targetWorkers: tgtW,
                activeWorkers: actW,
                connectingWorkers: connW,
                reconnectingWorkers: reconnW,
                retiringWorkers: retireW,
                turboState: state,
                processingWorkers: procW);
            LivePerformanceMetricsUpdated?.Invoke(snap);

            if (!force && (turboController == null || throughputOptimizer != null))
            {
                long prevEval = Interlocked.Read(ref lastPeriodicEvalTicks);
                if ((nowTicks - prevEval) >= TimeSpan.FromSeconds(1).Ticks &&
                    Interlocked.CompareExchange(ref lastPeriodicEvalTicks, nowTicks, prevEval) == prevEval)
                {
                    poolCounters.RequestThroughputEvaluation();
                }
            }
        }

        async Task WaitGlobalThrottleTrackedAsync(CancellationToken tok)
        {
            var sw = Stopwatch.StartNew();
            await WaitIfGloballyThrottledAsync(tok);
            sw.Stop();
            if (sw.Elapsed >= TimeSpan.FromMilliseconds(10))
            {
                perfMonitor.RecordThrottleWait(sw.Elapsed);
            }
        }

        void ReportProgressNow()
        {
            onProgress(
                Volatile.Read(ref completed),
                Volatile.Read(ref skipped),
                Volatile.Read(ref failed),
                total,
                Interlocked.Read(ref totalBytes));
            EmitLivePerformanceSnapshotThrottled();
        }

        void NotifyAutoTurboThrottle(string reason, ConcurrencyErrorSeverity severity)
        {
            perfMonitor.RecordThrottleHit();
            if (severity == ConcurrencyErrorSeverity.None) return;
            perfMonitor.ResetPerformanceWindowBaseline(poolCounters.ProcessingWorkers);
            compTracker.NotifyNonEvaluatedWindowReset();
            if (turboController == null) return;
            int liveCount = poolCounters.ProcessingWorkers > 0 ? poolCounters.ProcessingWorkers : (poolCounters.ActiveWorkers > 0 ? poolCounters.ActiveWorkers : turboController.CurrentLimit);
            var adj = turboController.RecordThrottleSignal(severity, liveCount);
            throughputOptimizer?.NotifyServerThrottleOrSafetyBackoff(
                perfMonitor.Elapsed.TotalSeconds, adj.NewLimit,
                Interlocked.Read(ref totalBytes), Volatile.Read(ref completed));
            if (adj.ShouldPersistLearnedCap)
            {
                _learnedConcurrencyCache.RecordLearnedCap(siteKey, adj.NewLimit);
            }
            if (adj.Applied)
            {
                if (adj.ShouldPersistLearnedCap)
                {
                    log($"[⚡ Auto-Turbo 上限学習] {reason} を検知したため並列数を {adj.PreviousLimit} → {adj.NewLimit} へ即時減速し、このサーバーの安全上限 ({adj.NewLimit}並列) を記憶しました。");
                    AutoTurboStatusChanged?.Invoke(LocalizationManager.T("status.auto_turbo_learned", adj.NewLimit));
                }
                else
                {
                    log($"[⚡ Auto-Turbo 一時減速] {reason} を検知したため一時的に並列数を {adj.PreviousLimit} → {adj.NewLimit} へ緩和します（回復後に自動再加速）。");
                    AutoTurboStatusChanged?.Invoke(LocalizationManager.T("status.auto_turbo_active", adj.NewLimit));
                }
            }
        }

        ManagedWorkerPoolSummary transferPoolSummary;
        using (perfMonitor.MeasurePhase(TransferPhaseKind.FileTransfer))
        transferPoolSummary = await AutoTurboConcurrencyController.RunManagedWorkerPoolWithSlotAsync<(int Index, TransferJob Job), IRemoteStorageClient>(
            jobReader: channel.Reader,
            totalJobCount: total,
            fixedMaxWorkers: fixedManualWorkers,
            controller: turboController,
            waitIfGloballyThrottledAsync: WaitGlobalThrottleTrackedAsync,
            connectWorkerAsync: (workerIdx, _, tok) => ConnectWorkerWithRetryAsync(
                connInfoSnapshot, profileSnapshot, lockedEnc, workerIdx, log, tok,
                onThrottleDetected: NotifyAutoTurboThrottle,
                shouldAbortOnThrottle: turboController != null ? () => turboController.ShouldAbortConnectingWorker(workerIdx) : null,
                waitIfThrottledAsync: WaitGlobalThrottleTrackedAsync,
                shouldAbortBeforeAttempt: turboController != null ? () => turboController.TryCancelConnectingIfExcess(workerIdx) : null,
                shouldPreferCompression: () => compTracker.ShouldUseCompressionForNewConnection() && connInfoSnapshot.Encryption.IsSftp(),
                shouldPreferDownloadCompression: () => compTracker.ShouldUseCompressionForNewConnection() && connInfoSnapshot.Encryption.IsWebDav() && string.Equals(directionLabel, "Download", StringComparison.OrdinalIgnoreCase),
                onCompressionFallback: reason => compTracker.RecordFallback(reason, workerIdx),
                onDownloadCompressionObservedDetailed: (enc, wireB, plainB, reqComp) => compTracker.ObserveWebDavDownloadTransfer(enc, wireB, plainB, reqComp),
                onAppliedStandardSwitch: () => compTracker.RecordAppliedStandardSwitch(workerIdx),
                onConnectedClient: (cli, requestedComp, wIdx, attemptId) =>
                {
                    if (connInfoSnapshot.Encryption.IsSftp())
                    {
                        compTracker.ObserveSftpConnectionNegotiated(requestedComp, cli.IsCompressionActive, cli.NegotiatedCompressionAlgorithm, wIdx, attemptId);
                    }
                },
                tryBeginSftpCompressedConnect: () =>
                {
                    if (!connInfoSnapshot.Encryption.IsSftp()) return (false, 0L);
                    bool ok = compTracker.TryBeginCompressedConnectAttempt(out long aid);
                    return (ok, aid);
                },
                onEndSftpCompressedConnect: aid => compTracker.EndCompressedConnectAttempt(aid),
                tryBeginWebDavCompressedRequest: () => connInfoSnapshot.Encryption.IsWebDav() && string.Equals(directionLabel, "Download", StringComparison.OrdinalIgnoreCase) && compTracker.TryBeginWebDavCompressedRequest(),
                onEndWebDavCompressedRequest: () => compTracker.EndWebDavCompressedRequest()),
            disposeClientAsync: (c, _) => c.DisposeAsync(),
            processJobAsync: async (workerIdx, clientSlot, item, tok) =>
            {
                    int jobIndex = item.Index;
                    var job = item.Job;
                    jobStates[jobIndex] = JobLifecycleState.InProgress;
                    long expectedJobBytes = Math.Max(0, job.Size);
                    perfMonitor.RecordJobStarted(expectedJobBytes);
                    try
                    {

                    bool wasSkipped = false;
                    // P2-07 / P1-02 / P1-03 / P2-02 (v1.2.5〜v1.2.8): 単発の上書き承認は「承認時に画面へ表示した版 (構造化メタデータスナップショット・試行回・非対応明示確認)」に厳密紐づけ、
                    // サーバー非対応 (Unsupported) と一時障害 (TransientError)・不明 (Unknown) を厳密区別する。
                    bool approvedForExistingOverwrite = false;
                    RemoteOverwriteMetadataSnapshot? approvedMetadata = null;
                    bool approvedWithNoMetadataWarning = false;
                    int approvedAttemptNumber = -1;
                    int currentUploadAttempt = 0;
                    void InvalidateSingleOverwriteApproval()
                    {
                        approvedForExistingOverwrite = false;
                        approvedMetadata = null;
                        approvedWithNoMetadataWarning = false;
                        approvedAttemptNumber = -1;
                    }
                    long actualBytes = Math.Max(0, job.Size);
                    long reportedStreamBytes = 0;

                    async Task<RemoteOverwriteMetadataSnapshot> ReadLiveOverwriteMetadataAsync(IRemoteStorageClient c, CancellationToken tok)
                    {
                        // P2-01 (v1.2.9): 最下層の SIZE / LIST フォールバック・MDTM・SHA-256 すべてから構造化 4 状態を一貫取得し、
                        // 途中の通信障害 (TransientError) が絶対に失われないようにする。
                        var (sz, szStatus) = await c.ProbeFileSizeWithListFallbackAsync(job.RemotePath, tok);
                        var (mod, modStatus) = await c.ProbeModifiedTimeUtcWithStatusAsync(job.RemotePath, tok);
                        var (sha, shaStatus) = await c.ProbeRemoteFileSha256WithStatusAsync(job.RemotePath, tok);
                        return new RemoteOverwriteMetadataSnapshot(sz, szStatus, mod, modStatus, sha, shaStatus);
                    }

                    async Task<bool> VerifyApprovedExistingVersionStillMatchesOnClientAsync(IRemoteStorageClient c, CancellationToken tok)
                    {
                        if (overwritePolicy == null || overwritePolicy.AlwaysOverwrite || overwritePolicy.ConfirmOverwriteAsync == null)
                        {
                            return true;
                        }
                        if (!approvedForExistingOverwrite || approvedMetadata == null) return false;

                        var liveMeta = await ReadLiveOverwriteMetadataAsync(c, tok);
                        if (liveMeta.HasTransientError)
                        {
                            throw new IOException($"切替直前のリモートメタデータ確認中に一時的な通信障害が発生しました: {job.RemotePath}");
                        }
                        bool isRetrySinceApproval = approvedAttemptNumber >= 0 && currentUploadAttempt > approvedAttemptNumber;
                        return DoesSingleOverwriteApprovalStillMatch(
                            approvedForExistingOverwrite,
                            approvedMetadata,
                            liveMeta,
                            isRetryAttempt: isRetrySinceApproval,
                            userAcknowledgedMetadataUnsupported: approvedWithNoMetadataWarning);
                    }

                    async Task<(bool Proceed, RemoteFileExistence ObservedExistence)> ConfirmOverwriteIfExistsAsync(IRemoteStorageClient c, CancellationToken tok, bool allowBatchCache = false)
                    {
                        string lastMismatchStopReason = $"上書き確認中にリモートファイルが継続的に更新されたため安全のため上書きを中止しました: {job.RemotePath}";
                        for (int confirmPass = 0; confirmPass < 3; confirmPass++)
                        {
                            RemoteFileExistence existence;
                            if (allowBatchCache && confirmPass == 0 && uploadBatchOptCtx != null &&
                                uploadBatchOptCtx.TryGetGuaranteedNotFoundFromCache(job.RemotePath, isManagedInternalTempFile: false))
                                existence = RemoteFileExistence.NotFound;
                            else
                                existence = await CheckRemoteFileExistsThreeStateAsync(c, job.RemotePath, tok);
                            if (existence == RemoteFileExistence.DirectoryConflict)
                            {
                                throw new NonRetryableTransferException(
                                    SafeUploadOutcome.RecoveryRequired,
                                    $"アップロード先に同名のディレクトリが存在するためファイルとして上書き・退避できません: {job.RemotePath}");
                            }
                            if (existence == RemoteFileExistence.Unknown)
                            {
                                throw new NonRetryableTransferException(
                                    SafeUploadOutcome.CommitStateUnknown,
                                    $"リモート対象の種類または存在状態を確認できないため安全停止しました（シンボリックリンク・権限不足・応答不明等）: {job.RemotePath}");
                            }

                            if (existence == RemoteFileExistence.NotFound)
                            {
                                InvalidateSingleOverwriteApproval();
                                return (true, RemoteFileExistence.NotFound);
                            }

                            if (overwritePolicy == null ||
                                overwritePolicy.AlwaysOverwrite ||
                                overwritePolicy.ConfirmOverwriteAsync == null)
                            {
                                return (true, existence);
                            }

                            var liveMeta = await ReadLiveOverwriteMetadataAsync(c, tok);
                            // P2-02 (v1.2.8): 一時的な通信障害 (TransientError) でメタデータが取得できない場合は、
                            // 非対応サーバー扱いへ緩和せずリトライ可能な IOException として再接続・再試行へ回す。
                            if (liveMeta.HasTransientError && !liveMeta.HasAnyMetadata)
                            {
                                throw new IOException($"上書き確認用のリモートメタデータ取得で一時的な通信障害が発生しました: {job.RemotePath}");
                            }

                            if (approvedForExistingOverwrite && approvedMetadata != null)
                            {
                                bool isRetrySinceApproval = approvedAttemptNumber >= 0 && currentUploadAttempt > approvedAttemptNumber;
                                if (DoesSingleOverwriteApprovalStillMatch(
                                        approvedForExistingOverwrite,
                                        approvedMetadata,
                                        liveMeta,
                                        isRetryAttempt: isRetrySinceApproval,
                                        userAcknowledgedMetadataUnsupported: approvedWithNoMetadataWarning))
                                {
                                    return (true, existence);
                                }

                                log($"[上書き再確認] 単発承認後の更新または再試行時の版確認が必要なため再確認します (承認時={approvedMetadata.Size} B / 現在={liveMeta.Size} B): {job.RemotePath}");
                                InvalidateSingleOverwriteApproval();
                            }

                            if (Volatile.Read(ref skipAllUploadExistingFlag) != 0)
                            {
                                log($"[上書きスキップ] {job.RemotePath}");
                                return (false, existence);
                            }

                            bool showNoMetadataWarning = liveMeta.IsConfirmedMetadataUnsupported;
                            var localInfo = new FileInfo(job.LocalPath);
                            var promptInfo = new UploadOverwritePromptInfo(
                                RemotePath: job.RemotePath,
                                LocalPath: job.LocalPath,
                                LocalSize: localInfo.Length,
                                LocalModified: localInfo.LastWriteTime,
                                RemoteSize: liveMeta.Size,
                                RemoteModified: liveMeta.ModifiedUtc,
                                MetadataUnavailableWarning: showNoMetadataWarning);

                            UploadOverwriteDecision decision;
                            await overwritePromptLock.WaitAsync(tok);
                            try
                            {
                                tok.ThrowIfCancellationRequested();

                                if (overwritePolicy.AlwaysOverwrite)
                                {
                                    approvedForExistingOverwrite = true;
                                    approvedMetadata = liveMeta;
                                    approvedWithNoMetadataWarning = showNoMetadataWarning;
                                    approvedAttemptNumber = currentUploadAttempt;
                                    return (true, existence);
                                }
                                if (Volatile.Read(ref skipAllUploadExistingFlag) != 0)
                                {
                                    log($"[上書きスキップ] {job.RemotePath}");
                                    return (false, existence);
                                }

                                decision = await overwritePolicy.ConfirmOverwriteAsync(promptInfo);
                                if (decision == UploadOverwriteDecision.OverwriteAlways)
                                {
                                    overwritePolicy.AlwaysOverwrite = true;
                                    overwritePolicy.OnAlwaysOverwriteEnabled?.Invoke();
                                    approvedForExistingOverwrite = true;
                                    approvedMetadata = liveMeta;
                                    approvedWithNoMetadataWarning = showNoMetadataWarning;
                                    approvedAttemptNumber = currentUploadAttempt;
                                    return (true, existence);
                                }
                                if (decision == UploadOverwriteDecision.SkipAll)
                                {
                                    Volatile.Write(ref skipAllUploadExistingFlag, 1);
                                    log($"[上書きスキップ(以降すべて)] {job.RemotePath}");
                                    return (false, existence);
                                }
                                if (decision == UploadOverwriteDecision.SkipOnce)
                                {
                                    log($"[上書きスキップ] {job.RemotePath}");
                                    return (false, existence);
                                }
                                if (decision != UploadOverwriteDecision.OverwriteOnce)
                                {
                                    Volatile.Write(ref userPromptCanceledFlag, 1);
                                    authErrorCts.Cancel();
                                    throw new OperationCanceledException(tok);
                                }
                            }
                            finally
                            {
                                overwritePromptLock.Release();
                            }

                            // P1-02 (v1.2.6) / P2-02 (v1.2.8): ユーザーが「上書き」を選んだ直後にリモート状態を再検証する。
                            var postEx = await CheckRemoteFileExistsThreeStateAsync(c, job.RemotePath, tok);
                            if (postEx == RemoteFileExistence.DirectoryConflict)
                            {
                                throw new NonRetryableTransferException(
                                    SafeUploadOutcome.RecoveryRequired,
                                    $"上書き確認中にアップロード先が同名ディレクトリへ変化したため中止しました: {job.RemotePath}");
                            }
                            if (postEx == RemoteFileExistence.Unknown)
                            {
                                throw new NonRetryableTransferException(
                                    SafeUploadOutcome.CommitStateUnknown,
                                    $"上書き確認直後にリモート対象の状態を確認できないため安全停止しました: {job.RemotePath}");
                            }
                            if (postEx == RemoteFileExistence.NotFound)
                            {
                                InvalidateSingleOverwriteApproval();
                                return (true, RemoteFileExistence.NotFound);
                            }

                            var postMeta = await ReadLiveOverwriteMetadataAsync(c, tok);
                            if (postMeta.HasTransientError)
                            {
                                throw new IOException($"上書き確認直後のメタデータ再検証で一時的な通信障害が発生しました: {job.RemotePath}");
                            }

                            bool stillSameAfterPrompt = DoesSingleOverwriteApprovalStillMatch(
                                hasSingleApproval: true,
                                approved: liveMeta,
                                live: postMeta,
                                isRetryAttempt: false,
                                userAcknowledgedMetadataUnsupported: showNoMetadataWarning);
                            if (stillSameAfterPrompt)
                            {
                                if (showNoMetadataWarning && postMeta.IsConfirmedMetadataUnsupported)
                                {
                                    log($"[上書き承認・メタデータ非対応サーバー] メタデータ非提供警告を確認のうえ明示承認されたため続行します（自動再試行時は再確認します）: {job.RemotePath}");
                                }
                                approvedForExistingOverwrite = true;
                                approvedMetadata = postMeta;
                                approvedWithNoMetadataWarning = showNoMetadataWarning;
                                approvedAttemptNumber = currentUploadAttempt;
                                return (true, RemoteFileExistence.Exists);
                            }

                            if (!postMeta.HasAnyMetadata && !postMeta.IsConfirmedMetadataUnsupported)
                            {
                                lastMismatchStopReason = $"上書き確認直後にリモートメタデータの取得状態が不明となったため（非対応と確定できないため）、安全のため上書きを中止しました: {job.RemotePath}";
                                log($"[上書き再確認・メタデータ状態不明] 承認後のメタデータ状態が不明 (Size={postMeta.SizeStatus}, Mod={postMeta.ModifiedStatus}, Sha={postMeta.Sha256Status}) のため再確認します: {job.RemotePath}");
                            }
                            else if (liveMeta.HasAnyMetadata && !postMeta.HasAnyMetadata)
                            {
                                lastMismatchStopReason = $"上書き確認直後にリモートファイルのメタデータ（サイズ／更新日時／SHA-256）を取得できなくなり同一性を検証できないため、安全のため上書きを中止しました: {job.RemotePath}";
                                log($"[上書き再確認・メタデータ取得不能] 承認後にメタデータを再取得できなかったため再確認します (表示時={liveMeta.Size} B -> 現在={postMeta.Size} B): {job.RemotePath}");
                            }
                            else
                            {
                                lastMismatchStopReason = $"上書き確認中にリモートファイルが継続的に更新されたため安全のため上書きを中止しました (確認時={liveMeta.Size} B -> 現在={postMeta.Size} B): {job.RemotePath}";
                                log($"[上書き再確認] 確認画面の表示中にリモートファイルが更新されたため再確認します (表示時={liveMeta.Size} B -> 現在={postMeta.Size} B): {job.RemotePath}");
                            }
                            InvalidateSingleOverwriteApproval();
                        }

                        throw new NonRetryableTransferException(
                            SafeUploadOutcome.RecoveryRequired,
                            lastMismatchStopReason);
                    }

                    // P1-01 / P1-02 / P1-04: バッチ開始時に確定した初回非上書き条件を使用
                    bool existedAtFirstAttempt = !job.IsUpload && !requireNonOverwriteAtStart[jobIndex];

                    RetryExecutionResult retryRes;
                    try
                    {
                    retryRes = await ExecuteWithRetryDetailedAsync(
                        async token =>
                        {
                            currentUploadAttempt++;
                            wasSkipped = false;
                            long prevReported = Interlocked.Exchange(ref reportedStreamBytes, 0);
                            if (prevReported > 0)
                            {
                                Interlocked.Add(ref totalBytes, -prevReported);
                                perfMonitor.RecordBytesProgress(-prevReported);
                                perfMonitor.RecordRetriedBytes(prevReported);
                            }

                            var workerClient = clientSlot.Current;
                            if (workerClient == null || !workerClient.IsConnected)
                            {
                                throw new IOException("ワーカー接続が切断されているため、共通再接続管理へ委譲します。");
                            }
                            // P2-01 (v1.7.3): 圧縮解除による再接続は共通再接続管理 (ExecuteWithRetryDetailedAsync) へ完全統合済み

                            var streamProgress = new SyncProgress<FtpProgress>(p =>
                            {
                                long transferred = Math.Max(0, p.TransferredBytes);
                                long prev = Interlocked.Read(ref reportedStreamBytes);
                                if (transferred > prev)
                                {
                                    long delta = transferred - prev;
                                    if (Interlocked.CompareExchange(ref reportedStreamBytes, transferred, prev) == prev)
                                    {
                                        Interlocked.Add(ref totalBytes, delta);
                                        perfMonitor.RecordBytesProgress(delta);
                                        ReportProgressNow();
                                    }
                                }
                            });

                            try
                            {
                                if (job.IsUpload)
                                {
                                    ValidateUploadSourceFilePath(job.LocalPath);
                                    ValidateNoReparsePointFromRoot(job.LocalPath);

                                    // 転送前の事前上書き確認（無駄な大容量アップロードを避ける）
                                    var (preProceed, preObservedExistence) = await ConfirmOverwriteIfExistsAsync(workerClient, token, allowBatchCache: true);
                                    if (!preProceed)
                                    {
                                        wasSkipped = true;
                                        return;
                                    }

                                    long currentLocalSize = new FileInfo(job.LocalPath).Length;
                                    actualBytes = currentLocalSize;

                                    // P1-01 / P2-07: 一時ファイル転送完了後・本ファイル切替直前に
                                    // 1) 転送中に新規作成された既存ファイルがあれば上書き確認を実施
                                    // 2) バックアップ有効時は変更検知・再退避＋マニフェスト更新を実施
                                    // 3) 承認・バックアップ時点の最新存在状態(Exists / NotFound)を返却し、最終存在確認と連動させる
                                    async Task<RemoteFileExistence> BeforeCommitSwapAsync(IRemoteStorageClient c, CancellationToken t)
                                    {
                                        using var _commitPhase = perfMonitor.MeasureWorkerSubPhase(TransferPhaseKind.CommitAndSwap);
                                        return await EvaluateBeforeCommitSwapCoreAsync(
                                            tok => ConfirmOverwriteIfExistsAsync(c, tok),
                                            backupSummary == null
                                                ? null
                                                : async tok => (await VerifyOrRebackupBeforeOverwriteAsync(
                                                    c, job.RemotePath, backupSummary, connInfoSnapshot, remoteBaseForManifest ?? "/", log, tok))?.Existence,
                                            InvalidateSingleOverwriteApproval,
                                            () => Volatile.Read(ref skipAllUploadExistingFlag) != 0,
                                            t);
                                    }

                                    try
                                    {
                                        async Task<(RemoteFileExistence Existence, long VerifiedSize)> EnsureBackupBeforeStagingAsync(IRemoteStorageClient c, long liveOrigSize, CancellationToken t)
                                        {
                                            if (backupSummary == null || !backupSummary.Enabled)
                                            {
                                                return (RemoteFileExistence.Exists, liveOrigSize);
                                            }
                                            BackupFileSnapshot? snap = null;
                                            backupSummary.Snapshots?.TryGetValue(job.RemotePath, out snap);
                                            if (DoesBackupSnapshotMatchLiveSize(snap, liveOrigSize))
                                            {
                                                return (RemoteFileExistence.Exists, liveOrigSize);
                                            }
                                            log($"[退避直前バックアップ再確認] 既存ファイルのサイズ変化またはバックアップ不整合を検知したため再退避します (実測={liveOrigSize} B): {job.RemotePath}");
                                            var rebackupResult = await VerifyOrRebackupBeforeOverwriteAsync(
                                                c, job.RemotePath, backupSummary, connInfoSnapshot, remoteBaseForManifest ?? "/", log, t);
                                            if (rebackupResult is { Existence: RemoteFileExistence.NotFound })
                                            {
                                                InvalidateSingleOverwriteApproval();
                                                return (RemoteFileExistence.NotFound, -1L);
                                            }
                                            return rebackupResult ?? (RemoteFileExistence.Exists, liveOrigSize);
                                        }

                                        await UploadFileAtomicSafeAsync(
                                            workerClient,
                                            connInfoSnapshot,
                                            profileSnapshot,
                                            lockedEnc,
                                            sessionId,
                                            job.LocalPath,
                                            job.RemotePath,
                                            currentLocalSize,
                                            streamProgress,
                                            BeforeCommitSwapAsync,
                                            log,
                                            token,
                                            onMainConfirmedNotFound: InvalidateSingleOverwriteApproval,
                                            ensureBackupMatchesSizeBeforeStagingAsync: backupSummary is { Enabled: true } ? EnsureBackupBeforeStagingAsync : null,
                                            remoteArchiveConfig: effectiveRemoteArchiveConfig,
                                            reservedArchiveRemotePaths: remoteArchiveBatchContext?.ReservedArchiveRemotePaths,
                                            remoteArchiveBatchContext: remoteArchiveBatchContext,
                                            backupStagedOldBeforeFinalSwapAsync: backupSummary is { Enabled: true }
                                                ? (c, stagedOld, liveSz, tok) => VerifyAndBackupStagedOldBeforeFinalSwapAsync(
                                                    c, stagedOld, job.RemotePath, liveSz, backupSummary, connInfoSnapshot, remoteBaseForManifest ?? "/", log, tok)
                                                : null,
                                            verifyLocalBackupStillIntactBeforeSwap: backupSummary is { Enabled: true }
                                                ? () =>
                                                {
                                                    if (backupSummary.Snapshots == null ||
                                                        !backupSummary.Snapshots.TryGetValue(job.RemotePath, out var latestSnap))
                                                    {
                                                        return false;
                                                    }
                                                    return IsExistingLocalBackupFileIntact(latestSnap);
                                                }
                                                : null,
                                            verifyApprovedExistingVersionStillMatchesAsync: VerifyApprovedExistingVersionStillMatchesOnClientAsync,
                                            getCurrentLocalBackupMetadata: backupSummary is { Enabled: true }
                                                ? () =>
                                                {
                                                    if (backupSummary.Snapshots != null &&
                                                        backupSummary.Snapshots.TryGetValue(job.RemotePath, out var latestSnap) &&
                                                        latestSnap.RemoteExisted)
                                                    {
                                                        return (LocalBackupRequirement.Required, latestSnap.BackupLocalPath ?? "", latestSnap.Sha256 ?? "", latestSnap.RemoteSize);
                                                    }
                                                    // P2-01 (v1.2.8): 既存ファイルが存在しない新規アップロードではバックアップ不要 (NotRequired) を返す
                                                    return (LocalBackupRequirement.NotRequired, "", "", -1L);
                                                }
                                                : null,
                                            getCurrentLocalBackupSnapshotLocation: backupSummary is { Enabled: true } && !string.IsNullOrWhiteSpace(backupSummary.SnapshotDirectory)
                                                ? () =>
                                                {
                                                    string snapDir = backupSummary.SnapshotDirectory;
                                                    string manPath = !string.IsNullOrWhiteSpace(backupSummary.ManifestPath)
                                                        ? backupSummary.ManifestPath
                                                        : Path.Combine(snapDir, "manifest.json");
                                                    return (snapDir, manPath);
                                                }
                                                : null,
                                            uploadBatchOptCtx: uploadBatchOptCtx,
                                            preConfirmedNotFound: preObservedExistence == RemoteFileExistence.NotFound);
                                    }
                                    catch (UploadSkippedByUserException)
                                    {
                                        wasSkipped = true;
                                        return;
                                    }
                                }
                                else
                                {
                                    // P2-14: 画面の現在フォルダではなく、ジョブ作成時の LocalBaseDir を優先使用して再試行時の誤ブロックを防止
                                    string rootToCheck = !string.IsNullOrWhiteSpace(job.LocalBaseDir)
                                        ? job.LocalBaseDir
                                        : (!string.IsNullOrWhiteSpace(localBaseRootDir)
                                            ? localBaseRootDir
                                            : (Path.GetDirectoryName(job.LocalPath) ?? job.LocalPath));
                                    ValidateNoReparsePointInPathHierarchy(rootToCheck, job.LocalPath);

                                    if (Directory.Exists(job.LocalPath))
                                    {
                                        throw new IOException($"ローカルに同名のフォルダが存在するため保存できません: {job.LocalPath}");
                                    }

                                    string? parentDir = Path.GetDirectoryName(job.LocalPath);
                                    if (!string.IsNullOrEmpty(parentDir))
                                    {
                                        if (File.Exists(parentDir))
                                        {
                                            throw new IOException($"保存先フォルダと同名のファイルがローカルに存在します: {parentDir}");
                                        }
                                        Directory.CreateDirectory(parentDir);
                                        ValidateNoReparsePointInPathHierarchy(rootToCheck, parentDir);
                                    }

                                    DownloadPathOwnershipMap.ValidateNotProtectedFtpdxSafetyFilePath(job.LocalPath);
                                    string dlResourceKey = BuildResourceKey(connInfoSnapshot);
                                    string canonicalDlRemoteForSkip = ToCanonicalRemotePath(connInfoSnapshot, job.RemotePath);
                                    // P2-09 / P1-01: スキップ候補のみリモート現在サイズをライブ確認してからスキップ確定（S3/WebDAV正規パス対応）
                                    if (await ShouldSkipSameSizeDownloadWithLiveRemoteSizeAsync(
                                            job,
                                            skipSameSize,
                                            dlResourceKey,
                                            batchDownloadOwnershipIndex?.Entries,
                                            existedAtFirstAttempt,
                                            t => TryGetVerifiedRemoteFileSizeAsync(workerClient, job.RemotePath, t),
                                            token,
                                            batchDownloadOwnershipIndex?.StrictUntrackedExistingProtection,
                                            canonicalDlRemoteForSkip))
                                    {
                                        wasSkipped = true;
                                        return;
                                    }

                                    string tmpPath = BuildIndependentLocalTempPath(job.LocalPath);
                                    try
                                    {
                                        var status = workerClient is WebDavRemoteStorageClient webDavDlClient
                                            ? await webDavDlClient.DownloadFileCoreAsync(tmpPath, job.RemotePath, job.Size, streamProgress, token)
                                            : await workerClient.DownloadFileAsync(tmpPath, job.RemotePath, streamProgress, token);

                                        if (status == FtpStatus.Skipped)
                                        {
                                            wasSkipped = true;
                                            TryDeleteFile(tmpPath);
                                            return;
                                        }
                                        if (status != FtpStatus.Success)
                                        {
                                            throw new IOException($"ダウンロード結果が異常です ({status})");
                                        }

                                        bool isAliasOrTransformed = IsJobAliasOrTransformedPath(job, rootToCheck);
                                        string canonicalDlRemotePath = ToCanonicalRemotePath(connInfoSnapshot, job.RemotePath);
                                        string finalLocalPath = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
                                            rootToCheck,
                                            job.LocalPath,
                                            canonicalDlRemotePath,
                                            dlResourceKey,
                                            isAliasOrTransformed,
                                            (resolvedFinalPath, allowOverwrite) =>
                                            {
                                                string? finalParent = Path.GetDirectoryName(resolvedFinalPath);
                                                if (!string.IsNullOrEmpty(finalParent))
                                                {
                                                    Directory.CreateDirectory(finalParent);
                                                    ValidateNoReparsePointInPathHierarchy(rootToCheck, finalParent);
                                                }
                                                ValidateNoReparsePointInPathHierarchy(rootToCheck, resolvedFinalPath);
                                                File.Move(tmpPath, resolvedFinalPath, overwrite: allowOverwrite);
                                            },
                                            candidateExistedBeforeDownload: existedAtFirstAttempt,
                                            preexistingLocalPathsAtStart: preexistingLocalPathsPerJob[jobIndex]);
                                        if (!string.Equals(finalLocalPath, job.LocalPath, StringComparison.OrdinalIgnoreCase))
                                        {
                                            log($"[保存先変更] 衝突回避のため保存先を変更しました: {job.RemotePath} -> {finalLocalPath}");
                                        }
                                        try { actualBytes = new FileInfo(finalLocalPath).Length; } catch { }
                                    }
                                    catch
                                    {
                                        TryDeleteFile(tmpPath);
                                        throw;
                                    }
                                }
                            }
                            finally
                            {
                                streamProgress.Complete();
                            }
                        },
                        async token =>
                        {
                            await clientSlot.DisposeCurrentAsync();
                            long txAttemptId = 0;
                            bool reqSftpComp = false;
                            try
                            {
                                if (connInfoSnapshot.Encryption.IsSftp())
                                {
                                    reqSftpComp = compTracker.TryBeginCompressedConnectAttempt(out txAttemptId);
                                }
                                bool isDavDl = connInfoSnapshot.Encryption.IsWebDav() && string.Equals(directionLabel, "Download", StringComparison.OrdinalIgnoreCase);
                                bool useDavComp = compTracker.ShouldUseCompressionForNewConnection() && isDavDl;
                                var fresh = CreateClient(
                                    connInfoSnapshot,
                                    preferCompression: reqSftpComp,
                                    preferDownloadCompression: useDavComp,
                                    onCompressionFallback: reason => compTracker.RecordFallback(reason, workerIdx, txAttemptId),
                                    onDownloadCompressionObservedDetailed: (enc, wireB, plainB, reqComp) => compTracker.ObserveWebDavDownloadTransfer(enc, wireB, plainB, reqComp),
                                    shouldAllowDownloadCompression: () => compTracker.ShouldUseCompressionForNewConnection() && isDavDl,
                                    onAppliedStandardSwitch: () => compTracker.RecordAppliedStandardSwitch(workerIdx),
                                    tryBeginWebDavCompressedRequest: () => isDavDl && compTracker.TryBeginWebDavCompressedRequest(),
                                    onEndWebDavCompressedRequest: () => compTracker.EndWebDavCompressedRequest());
                                await clientSlot.ReplaceAsync(fresh);
                                await ConnectClientAsync(fresh, connInfoSnapshot, profileSnapshot, token, lockedEnc, log: log);
                                if (connInfoSnapshot.Encryption.IsSftp())
                                {
                                    compTracker.ObserveSftpConnectionNegotiated(reqSftpComp, fresh.IsCompressionActive, fresh.NegotiatedCompressionAlgorithm, workerIdx, txAttemptId);
                                    txAttemptId = 0;
                                }
                            }
                            finally
                            {
                                if (txAttemptId > 0) compTracker.EndCompressedConnectAttempt(txAttemptId);
                            }
                        },
                        job.RemotePath,
                        log,
                        tok,
                        onThrottleDetectedWithSeverity: NotifyAutoTurboThrottle,
                        onReconnectStateChanged: isReconnecting =>
                        {
                            poolCounters.MarkReconnecting(workerIdx, isReconnecting);
                            if (turboController == null)
                            {
                                perfMonitor.ResetPerformanceWindowBaseline(poolCounters.ProcessingWorkers);
                                compTracker.NotifyNonEvaluatedWindowReset();
                                return;
                            }
                            if (isReconnecting) turboController.MarkWorkerReconnecting(workerIdx);
                            else turboController.MarkWorkerConnected(workerIdx);
                        },
                        waitIfGloballyThrottledAsync: WaitGlobalThrottleTrackedAsync,
                        shouldAbortReconnectForLimit: turboController != null ? () => turboController.TryRetireIfExcessWorker(workerIdx) : null,
                        isClientConnected: () => clientSlot.Current?.IsConnected == true,
                        onRetryAttempt: () => perfMonitor.RecordRetry(),
                        onReconnectAttempt: () => perfMonitor.RecordReconnect(),
                        shouldReconnectForModeSwitch: () =>
                            connInfoSnapshot.Encryption.IsSftp() &&
                            clientSlot.Current is { IsConnected: true, IsCompressionActive: true } &&
                            !compTracker.ShouldUseCompressionForNewConnection(),
                        onModeSwitchReconnectCompleted: () => compTracker.RecordAppliedStandardSwitch(workerIdx));
                    }
                    catch (OperationCanceledException)
                    {
                        long canceledPartial = Interlocked.Exchange(ref reportedStreamBytes, 0);
                        if (canceledPartial > 0)
                        {
                            Interlocked.Add(ref totalBytes, -canceledPartial);
                            perfMonitor.RecordBytesProgress(-canceledPartial);
                            perfMonitor.RecordDiscardedBytes(canceledPartial);
                        }
                        throw;
                    }

                    bool success = retryRes.Success;
                    string? lastErr = retryRes.LastError;
                    bool isAuthFatal = retryRes.IsAuthFatal;
                    bool isSecurityRejected = retryRes.IsSecurityRejected;
                    if (retryRes.AbortedByLimitForRequeue)
                    {
                        long prevRep = Interlocked.Exchange(ref reportedStreamBytes, 0);
                        if (prevRep > 0)
                        {
                            Interlocked.Add(ref totalBytes, -prevRep);
                            perfMonitor.RecordBytesProgress(-prevRep);
                            perfMonitor.RecordRetriedBytes(prevRep);
                        }
                        jobStates[jobIndex] = JobLifecycleState.Pending;
                        return new WorkerJobResult<IRemoteStorageClient>(
                            UpdatedClient: clientSlot.Current,
                            CompletedForRampUp: false,
                            IsAuthFatal: false,
                            RequeueJob: true);
                    }

                    if (success)
                    {
                        if (wasSkipped)
                        {
                            long prevRep = Interlocked.Exchange(ref reportedStreamBytes, 0);
                            if (prevRep > 0)
                            {
                                Interlocked.Add(ref totalBytes, -prevRep);
                                perfMonitor.RecordBytesProgress(-prevRep);
                            }
                            jobStates[jobIndex] = JobLifecycleState.Skipped;
                            Interlocked.Increment(ref skipped);
                            perfMonitor.RecordFileSkipped();
                        }
                        else
                        {
                            long alreadyRep = Interlocked.Read(ref reportedStreamBytes);
                            long remainingBytes = actualBytes - alreadyRep;
                            if (remainingBytes > 0) Interlocked.Add(ref totalBytes, remainingBytes);
                            jobStates[jobIndex] = JobLifecycleState.Completed;
                            Interlocked.Increment(ref completed);
                            perfMonitor.RecordFileCompleted(actualBytes, alreadyRep);
                        }
                    }
                    else
                    {
                        long prevRep = Interlocked.Exchange(ref reportedStreamBytes, 0);
                        if (prevRep > 0)
                        {
                            Interlocked.Add(ref totalBytes, -prevRep);
                            perfMonitor.RecordBytesProgress(-prevRep);
                            perfMonitor.RecordDiscardedBytes(prevRep);
                        }
                        jobStates[jobIndex] = JobLifecycleState.Failed;
                        Interlocked.Increment(ref failed);
                        perfMonitor.RecordFileFailed();
                        var failedJobToRecord = (!job.IsUpload && !existedAtFirstAttempt && !job.RequireNonOverwriteOnRetry)
                            ? job with { RequireNonOverwriteOnRetry = true }
                            : job;
                        failures.Add(new FailedTransferItem(
                            failedJobToRecord,
                            lastErr ?? "不明なエラー",
                            DateTime.Now,
                            siteKey,
                            connInfoSnapshot.Host,
                            connInfoSnapshot.Port,
                            connInfoSnapshot.User,
                            sessionId));

                        if (isAuthFatal)
                        {
                            if (Interlocked.Exchange(ref authFailedFlag, 1) == 0)
                            {
                                log("[致命的] 認証エラー(530)を検知したため全転送を停止します");
                            }
                            authErrorCts.Cancel();
                        }
                    }

                    ReportProgressNow();
                    return new WorkerJobResult<IRemoteStorageClient>(
                        UpdatedClient: clientSlot.Current,
                        CompletedForRampUp: success && !wasSkipped,
                        IsAuthFatal: isAuthFatal,
                        AuthFatalMessage: lastErr,
                        IsSecurityRejected: isSecurityRejected,
                        SecurityRejectedMessage: isSecurityRejected ? lastErr : null);
                    }
                    finally
                    {
                        perfMonitor.RecordJobEnded(expectedJobBytes);
                    }
            },
            onAuthFatal: msg =>
            {
                if (Interlocked.Exchange(ref authFailedFlag, 1) == 0)
                {
                    log($"[致命的] 認証エラーを検知したため全転送とワーカー補充を停止します: {msg}");
                }
                authErrorCts.Cancel();
            },
            onSecurityRejected: msg =>
            {
                log($"[安全停止] セキュリティ検証拒否のため追加ワーカー接続・補充を停止します: {msg}");
                authErrorCts.Cancel();
            },
            onRampUp: newLim =>
            {
                if (throughputOptimizer == null)
                {
                    log($"[⚡ Auto-Turbo 加速] 安定転送を確認したため並列数を {newLim} 並列へ引き上げました。");
                }
                AutoTurboStatusChanged?.Invoke(LocalizationManager.T("status.auto_turbo_active", newLim));
            },
            ct: authErrorCts.Token,
            onUnexpectedWorkerException: (wid, ex) =>
            {
                log($"[ワーカー#{wid + 1} 予期しない例外] 未完了ジョブを再試行対象として安全回収します: {ex.Message}");
            },
            runtimeCounters: poolCounters,
            isGlobalThrottleActive: () => Interlocked.Read(ref _globalThrottleUntilTicks) > DateTime.UtcNow.Ticks,
            onWorkerConnectDuration: dur => perfMonitor.AddWorkerSubPhaseDuration(TransferPhaseKind.ServerConnect, dur),
            onEvaluateThroughputProposal: (turboController != null && throughputOptimizer != null)
                ? (curLimit, procWorkers, remJobs) =>
                {
                    bool inStab = throughputOptimizer.IsInStabilizationDelay(perfMonitor.Elapsed.TotalSeconds) || compTracker.IsTransitioningCompression;
                    if (inStab)
                    {
                        compTracker.NotifyNonEvaluatedWindowReset();
                    }
                    long txCompEpochNow = compTracker.CompressionEpoch;
                    if (!perfMonitor.TryConsumeAtomicPerformanceWindow(throughputOptimizer.WindowDuration, procWorkers, forceResetOnly: inStab, out var atomicWin, expectedCompressionEpoch: txCompEpochNow))
                    {
                        return null;
                    }
                    var proposal = throughputOptimizer.ProposeFromAtomicWindow(
                        atomicWin, curLimit, turboController.EffectiveCeiling, turboController.HasLearnedCap, remJobs);
                    bool IsTxContextConsistent() =>
                        atomicWin.HasConsistentCompressionEpoch &&
                        !compTracker.IsTransitioningCompression &&
                        compTracker.CompressionEpoch == proposal.CompressionEpochAtProposal &&
                        throughputOptimizer.CompressionEpoch == proposal.CompressionEpochAtProposal;

                    return new ManagedThroughputProposal(
                        HasAdjustmentRequest: proposal.Action != AutoTurboSpeedAction.None,
                        RequestedTargetWorkers: proposal.ProposedTargetWorkers,
                        RequiresLimitChange: proposal.RequiresLimitChange,
                        OnSafetyOutcome: (approved, appliedLim) =>
                        {
                            var finalDec = throughputOptimizer.CommitProposalOutcome(
                                proposal, approved, appliedLim,
                                verifyStillCurrentSafetyState: () =>
                                    (!approved || turboController.CurrentLimit == appliedLim) &&
                                    IsTxContextConsistent());
                            if (!string.IsNullOrWhiteSpace(finalDec.LogMessage) && (!finalDec.IsDetailedLogOnly || EnableDetailedPerformanceLog))
                            {
                                log(finalDec.LogMessage);
                            }
                            if (finalDec.Action != AutoTurboSpeedAction.None)
                            {
                                string badgeKey = finalDec.PhaseState == AutoTurboPhaseState.Optimized
                                    ? "status.auto_turbo_optimized"
                                    : "status.auto_turbo_active";
                                AutoTurboStatusChanged?.Invoke(LocalizationManager.T(badgeKey, finalDec.TargetWorkers));
                            }
                            bool staleProposalRejected = proposal.Action != AutoTurboSpeedAction.None && finalDec.Action == AutoTurboSpeedAction.None;
                            if (!staleProposalRejected && IsTxContextConsistent() &&
                                atomicWin.DurationSec > 0.1 && (atomicWin.DeltaBytes > 0 || atomicWin.DeltaFiles > 0))
                            {
                                double winMBps = atomicWin.DeltaBytes / (1024.0 * 1024.0) / atomicWin.DurationSec;
                                double winFps = atomicWin.DeltaFiles / atomicWin.DurationSec;
                                bool safetyActive = !approved || turboController.IsInTemporaryBackoffCooldown ||
                                                    Interlocked.Read(ref _globalThrottleUntilTicks) > DateTime.UtcNow.Ticks;
                                compTracker.EvaluateMeasuredPerformance(
                                    atomicWin.EndElapsedSec,
                                    winMBps,
                                    finalDec.PhaseState,
                                    out _,
                                    currentBucket: atomicWin.DominantBucket,
                                    currentWorkers: appliedLim,
                                    windowWasSustained: proposal.WindowWasSustained,
                                    parallelAdjustmentOccurred: finalDec.Action != AutoTurboSpeedAction.None,
                                    safetyThrottleOrCooldownActive: safetyActive,
                                    measuredWindowFilesPerSec: winFps,
                                    windowDurationSec: atomicWin.DurationSec,
                                    expectedCompressionEpoch: atomicWin.EndCompressionEpoch);
                            }
                            else
                            {
                                compTracker.NotifyNonEvaluatedWindowReset();
                            }
                        },
                        IsContextStillValid: IsTxContextConsistent);
                }
                : null,
            onEvaluateManualCompressionWithRemaining: (turboController == null)
                ? (manualLimit, procWorkers, remJobs) =>
                {
                    bool txTrans = compTracker.IsTransitioningCompression;
                    long txCompEpochNow = compTracker.CompressionEpoch;
                    if (txTrans)
                    {
                        compTracker.NotifyNonEvaluatedWindowReset();
                    }
                    if (!perfMonitor.TryConsumeAtomicPerformanceWindow(TimeSpan.FromSeconds(5.0), procWorkers, forceResetOnly: txTrans, out var manWin, expectedCompressionEpoch: txCompEpochNow))
                    {
                        return;
                    }
                    bool epochConsistent = manWin.HasConsistentCompressionEpoch && manWin.EndCompressionEpoch == compTracker.CompressionEpoch && !compTracker.IsTransitioningCompression;
                    if (epochConsistent && manWin.DurationSec > 0.1 && (manWin.DeltaBytes > 0 || manWin.DeltaFiles > 0))
                    {
                        double winMBps = manWin.DeltaBytes / (1024.0 * 1024.0) / manWin.DurationSec;
                        double winFps = manWin.DeltaFiles / manWin.DurationSec;
                        bool safetyActive = Interlocked.Read(ref _globalThrottleUntilTicks) > DateTime.UtcNow.Ticks;
                        bool sustained = ThroughputAutoTurboOptimizer.IsManualLearningWindowSustained(manualLimit, manWin, remJobs);
                        compTracker.EvaluateMeasuredPerformance(
                            manWin.EndElapsedSec, winMBps, AutoTurboPhaseState.Manual, out _,
                            currentBucket: manWin.DominantBucket, currentWorkers: manualLimit,
                            windowWasSustained: sustained, parallelAdjustmentOccurred: false,
                            safetyThrottleOrCooldownActive: safetyActive,
                            measuredWindowFilesPerSec: winFps,
                            windowDurationSec: manWin.DurationSec,
                            expectedCompressionEpoch: manWin.EndCompressionEpoch);
                    }
                    else
                    {
                        compTracker.NotifyNonEvaluatedWindowReset();
                    }
                }
                : null);

        if (turboController != null)
        {
            log($"[⚡ Auto-Turbo 完了] 最大到達並列: {turboController.PeakLimitReached}並列 / 終了時並列: {turboController.CurrentLimit}並列 / 制限検知: {turboController.ThrottleEvents}回 (重複集約: {turboController.CoalescedThrottleEvents}回 / 予約中止: {transferPoolSummary.AbortedBeforeConnectCount}回)");
        }
        if (uploadBatchOptCtx != null && (uploadBatchOptCtx.CacheNotFoundHits > 0 || uploadBatchOptCtx.SkippedCreateDirCalls > 0 || uploadBatchOptCtx.PreCreatedDirCount > 0))
        {
            log($"[⚡ 高速化サマリー] 親フォルダ事前確認: {uploadBatchOptCtx.PreScannedDirCount:N0}件 / 事前作成: {uploadBatchOptCtx.PreCreatedDirCount:N0}件 / 存在確認キャッシュヒット: {uploadBatchOptCtx.CacheNotFoundHits:N0}回 / 重複フォルダ作成省略: {uploadBatchOptCtx.SkippedCreateDirCalls:N0}回");
        }

        bool authFailed = Volatile.Read(ref authFailedFlag) != 0 || transferPoolSummary.AuthFailed;
        bool wasCanceled = ct.IsCancellationRequested || Volatile.Read(ref userPromptCanceledFlag) != 0;
        var canceledItems = new List<FailedTransferItem>();

        // P1-04 / P2-11: キャンセル・認証停止・その他中断のすべての未完了ジョブ回収で RequireNonOverwriteOnRetry を引き継ぐ
        int extraFailed = CollectUnfinishedJobsWithSafetyFlags(
            jobs,
            jobStates,
            requireNonOverwriteAtStart,
            wasCanceled,
            authFailed,
            transferPoolSummary.EverConnectedWorkers,
            siteKey,
            connInfoSnapshot,
            sessionId,
            canceledItems,
            failures,
            securityRejected: transferPoolSummary.SecurityRejected,
            fatalAbortReason: transferPoolSummary.FatalErrorMessage,
            unexpectedExceptionCount: transferPoolSummary.UnexpectedExceptions.Count);
        if (extraFailed > 0) Interlocked.Add(ref failed, extraFailed);

        ReportProgressNow();
        EmitLivePerformanceSnapshotThrottled(force: true);
        AutoTurboStatusChanged?.Invoke("");
        // P2-07 (v1.7.2): 転送完了時にランタイムトラッカーの確定最終状態をモニターへ完全同期
        perfMonitor.SetCompressionTelemetry(compTracker.BuildTelemetrySnapshot());

        var finalPerfReport = perfMonitor.BuildFinalReport(
            finalTargetWorkers: turboController?.CurrentLimit ?? fixedManualWorkers,
            optimalWorkersCandidate: throughputOptimizer?.BestWorkers,
            baselineInitialMBps: throughputOptimizer?.BaselineMBps,
            optimalMBps: throughputOptimizer?.BestMBps,
            speedImprovementPercent: throughputOptimizer?.ComputeComparableImprovementPercent(),
            completedOverride: Volatile.Read(ref completed),
            skippedOverride: Volatile.Read(ref skipped),
            failedOverride: Volatile.Read(ref failed),
            transferredBytesOverride: Interlocked.Read(ref totalBytes),
            maxActiveWorkersOverride: Math.Max(transferPoolSummary.MaxConcurrentActive, poolCounters.MaxConcurrentActive),
            canceledOverride: canceledItems.Count,
            speedImprovementBasis: throughputOptimizer?.SpeedImprovementBasis,
            scanErrorCount: priorScanErrorCount,
            backupPerformanceReport: backupSummary?.PerformanceReport,
            optimizationChangeCount: throughputOptimizer?.OptimizationChangeCount ?? 0);

        LastTransferPerformanceReport = finalPerfReport;
        // P2-04 (v1.7.4): 失敗ゼロ・キャンセルゼロ・純粋圧縮/非圧縮状態かつ有効定常計測区間が存在する場合のみ学習保存
        // （転送全体の平均値や未計測の fixedManualWorkers を代替保存しない）
        CompressionLearningState txLearnState = compTracker.LearningState;
        bool txCleanFinished = finalPerfReport.CompletedFiles >= 5 &&
                               finalPerfReport.FailedFiles == 0 &&
                               finalPerfReport.CanceledFiles == 0 &&
                               !wasCanceled && !authFailed && !transferPoolSummary.SecurityRejected;
        if (txCleanFinished && txLearnState != CompressionLearningState.Mixed)
        {
            if (throughputOptimizer != null &&
                throughputOptimizer.TryGetBestProfileSnapshot(out var bestProfBucket, out int bestProfW, out double bestProfMb, out double bestProfFps, out int bestProfWindows))
            {
                bool txPureComp = txLearnState == CompressionLearningState.PureCompressed;
                _sitePerformanceProfileCache.RecordProfile(new SitePerformanceProfile(
                    SiteKey: siteKey,
                    Protocol: connInfoSnapshot.Encryption,
                    Direction: directionLabel,
                    BackupEnabled: backupSummary is { Enabled: true },
                    DominantSizeBucket: bestProfBucket,
                    OptimalWorkers: bestProfW,
                    AverageMBps: bestProfMb,
                    AverageFilesPerSec: bestProfFps,
                    ConfidenceSamples: bestProfWindows,
                    MeasuredAtUtc: DateTime.UtcNow,
                    CompressionActive: txPureComp));
                compTracker.RecordFinalThroughputForLearning(bestProfBucket, bestProfMb, bestProfFps, bestProfW, allowFallbackWhenNoSteadyWindow: bestProfWindows >= 1);
            }
            else
            {
                compTracker.RecordSteadyThroughputForLearning();
            }
        }

        if (!deferPerformanceReportLog && total > 0)
        {
            log(finalPerfReport.FormatTextReport(LocalizationManager.T));
        }

        return new TransferResult(
            Completed: Volatile.Read(ref completed),
            Skipped: Volatile.Read(ref skipped),
            Failed: Volatile.Read(ref failed),
            WasCanceled: wasCanceled,
            AuthFailed: authFailed,
            Failures: failures.ToList(),
            CanceledCount: canceledItems.Count,
            CanceledItems: canceledItems,
            SecurityRejected: transferPoolSummary.SecurityRejected,
            FatalAbortReason: transferPoolSummary.FatalErrorMessage,
            UnexpectedWorkerExceptionCount: transferPoolSummary.UnexpectedExceptions.Count,
            PerformanceReport: finalPerfReport);
    }

    /// <summary>
    /// P2-01 / P2-02 / P2-03 / P2-04 (v1.5.2): 構造化された初期接続結果 (WorkerConnectResult) を返すワーカー接続コア。
    /// ・各試行前に最新並列上限 (shouldAbortOnThrottle) とグローバル待機 (waitIfThrottledAsync) を再確認する。
    /// ・認証エラー (530 / RemoteAuthenticationException) およびセキュリティ拒否 (ホスト鍵・証明書失敗) は
    ///   1 回目で即座にリトライを打ち切り、呼び出し元でのワーカー補充を確実に禁止する。
    /// ・接続制限は ConfirmedServerLimit / TemporaryCongestion へ厳密分類して通知する。
    /// </summary>
    internal static async Task<WorkerConnectResult<TClient>> ConnectWorkerWithRetryStructuredCoreAsync<TClient>(
        int workerIdx,
        Func<int, CancellationToken, Task<TClient>> connectAttemptAsync,
        Action<string> log,
        CancellationToken ct,
        Action<string, ConcurrencyErrorSeverity>? onThrottleDetected = null,
        Func<bool>? shouldAbortOnThrottle = null,
        Func<CancellationToken, Task>? waitIfThrottledAsync = null,
        int retryBaseDelayMs = 700,
        Func<bool>? shouldAbortBeforeAttempt = null) where TClient : class
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (ct.IsCancellationRequested)
                return new WorkerConnectResult<TClient>(WorkerConnectOutcomeKind.Canceled, null, "キャンセルされました");

            if (waitIfThrottledAsync != null)
            {
                try { await waitIfThrottledAsync(ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return new WorkerConnectResult<TClient>(WorkerConnectOutcomeKind.Canceled, null, "キャンセルされました");
                }
            }

            if (shouldAbortBeforeAttempt?.Invoke() == true)
            {
                log($"[ワーカー#{workerIdx + 1}] 並列上限の縮小により接続開始前に待機枠を解放しました");
                return new WorkerConnectResult<TClient>(WorkerConnectOutcomeKind.AbortedByLimit, null, "並列上限縮小により接続中止");
            }

            try
            {
                var client = await connectAttemptAsync(attempt, ct);
                return new WorkerConnectResult<TClient>(WorkerConnectOutcomeKind.Succeeded, client);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new WorkerConnectResult<TClient>(WorkerConnectOutcomeKind.Canceled, null, "キャンセルされました");
            }
            catch (Exception ex)
            {
                var remoteAuthEx = FindRemoteAuthenticationException(ex);
                if (remoteAuthEx != null || IsDefinitiveFtpAuthenticationFailure(ex))
                {
                    string msg = remoteAuthEx?.Message ?? ex.Message;
                    log($"[ワーカー#{workerIdx + 1}] 認証失敗のため再試行・補充を停止します: {msg}");
                    return new WorkerConnectResult<TClient>(WorkerConnectOutcomeKind.AuthenticationFailed, null, msg);
                }

                if (TransferConcurrencyPolicy.IsSecurityRejectionConnectError(ex))
                {
                    log($"[ワーカー#{workerIdx + 1}] セキュリティ拒否のため再試行・補充を停止します: {ex.Message}");
                    return new WorkerConnectResult<TClient>(WorkerConnectOutcomeKind.SecurityRejected, null, ex.Message);
                }

                var severity = TransferConcurrencyPolicy.ClassifyConcurrencyError(ex);
                if (severity != ConcurrencyErrorSeverity.None)
                {
                    onThrottleDetected?.Invoke($"ワーカー#{workerIdx + 1} 接続制限 ({ex.Message})", severity);
                    if (shouldAbortOnThrottle?.Invoke() == true)
                    {
                        log($"[ワーカー#{workerIdx + 1}] 接続制限を即時検知したため追加接続を中止しました: {ex.Message}");
                        return new WorkerConnectResult<TClient>(WorkerConnectOutcomeKind.ConcurrencyLimited, null, ex.Message);
                    }
                    if (attempt == 2)
                    {
                        log($"[ワーカー#{workerIdx + 1}] 接続制限により接続を終了します: {ex.Message}");
                        return new WorkerConnectResult<TClient>(WorkerConnectOutcomeKind.ConcurrencyLimited, null, ex.Message);
                    }
                }
                else if (attempt == 2)
                {
                    log($"[ワーカー#{workerIdx + 1}] 接続失敗: {ex.Message}");
                    return new WorkerConnectResult<TClient>(WorkerConnectOutcomeKind.TransientFailed, null, ex.Message);
                }

                if (retryBaseDelayMs > 0)
                {
                    try { await Task.Delay(retryBaseDelayMs * (attempt + 1), ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return new WorkerConnectResult<TClient>(WorkerConnectOutcomeKind.Canceled, null, "キャンセルされました");
                    }
                }
            }
        }
        return new WorkerConnectResult<TClient>(WorkerConnectOutcomeKind.TransientFailed, null, "接続試行の上限に達しました");
    }

    internal static async Task<TClient?> ConnectWorkerWithRetryCoreAsync<TClient>(
        int workerIdx,
        Func<int, CancellationToken, Task<TClient>> connectAttemptAsync,
        Action<string> log,
        CancellationToken ct,
        Action<string>? onThrottleDetected = null,
        Func<bool>? shouldAbortOnThrottle = null,
        int retryBaseDelayMs = 700) where TClient : class
    {
        var res = await ConnectWorkerWithRetryStructuredCoreAsync(
            workerIdx,
            connectAttemptAsync,
            log,
            ct,
            onThrottleDetected: onThrottleDetected == null ? null : (msg, _) => onThrottleDetected(msg),
            shouldAbortOnThrottle: shouldAbortOnThrottle,
            waitIfThrottledAsync: null,
            retryBaseDelayMs: retryBaseDelayMs);
        return res.Client;
    }

    private static Task<WorkerConnectResult<IRemoteStorageClient>> ConnectWorkerWithRetryAsync(
        FtpConnectionInfo info,
        FtpProfile? cachedProfile,
        FtpEncryptionMode? lockedEncryptionMode,
        int workerIdx,
        Action<string> log,
        CancellationToken ct,
        Action<string, ConcurrencyErrorSeverity>? onThrottleDetected = null,
        Func<bool>? shouldAbortOnThrottle = null,
        Func<CancellationToken, Task>? waitIfThrottledAsync = null,
        Func<bool>? shouldAbortBeforeAttempt = null,
        Func<bool>? shouldPreferCompression = null,
        Func<bool>? shouldPreferDownloadCompression = null,
        Action<string>? onCompressionFallback = null,
        Action<string, long, long, bool>? onDownloadCompressionObservedDetailed = null,
        Action? onAppliedStandardSwitch = null,
        Action<IRemoteStorageClient, bool, int, long>? onConnectedClient = null,
        Func<(bool Allowed, long AttemptId)>? tryBeginSftpCompressedConnect = null,
        Action<long>? onEndSftpCompressedConnect = null,
        Func<bool>? tryBeginWebDavCompressedRequest = null,
        Action? onEndWebDavCompressedRequest = null)
        => ConnectWorkerWithRetryStructuredCoreAsync<IRemoteStorageClient>(
            workerIdx,
            async (attempt, token) =>
            {
                IRemoteStorageClient? client = null;
                long compConnectAttemptId = 0;
                bool useSftpComp = false;
                try
                {
                    if (info.Encryption.IsSftp() && tryBeginSftpCompressedConnect != null)
                    {
                        var beginRes = tryBeginSftpCompressedConnect();
                        useSftpComp = beginRes.Allowed;
                        compConnectAttemptId = beginRes.AttemptId;
                    }
                    else
                    {
                        useSftpComp = shouldPreferCompression?.Invoke() == true;
                    }
                    bool useDavComp = shouldPreferDownloadCompression?.Invoke() == true;
                    client = CreateClient(
                        info,
                        preferCompression: useSftpComp,
                        preferDownloadCompression: useDavComp,
                        onCompressionFallback: onCompressionFallback,
                        onDownloadCompressionObservedDetailed: onDownloadCompressionObservedDetailed,
                        shouldAllowDownloadCompression: shouldPreferDownloadCompression,
                        onAppliedStandardSwitch: onAppliedStandardSwitch,
                        tryBeginWebDavCompressedRequest: tryBeginWebDavCompressedRequest,
                        onEndWebDavCompressedRequest: onEndWebDavCompressedRequest);
                    await ConnectClientAsync(client, info, attempt == 0 ? cachedProfile : null, token, lockedEncryptionMode, log: log);
                    onConnectedClient?.Invoke(client, useSftpComp, workerIdx, compConnectAttemptId);
                    compConnectAttemptId = 0; // Handled atomically by ObserveSftpConnectionNegotiated
                    return client;
                }
                catch
                {
                    if (client != null) try { await client.DisposeAsync(); } catch { }
                    throw;
                }
                finally
                {
                    if (compConnectAttemptId > 0)
                    {
                        onEndSftpCompressedConnect?.Invoke(compConnectAttemptId);
                    }
                }
            },
            log,
            ct,
            onThrottleDetected,
            shouldAbortOnThrottle,
            waitIfThrottledAsync,
            shouldAbortBeforeAttempt: shouldAbortBeforeAttempt);

    /// <summary>
    /// P2-03 (v1.5.3): 待機中に他ワーカーがグローバルスロットル期限を延長した場合も最新期限まで継続待機するコア。
    /// </summary>
    internal static async Task WaitIfGloballyThrottledCoreAsync(
        Func<long> getUntilTicks,
        Func<DateTime> utcNowProvider,
        Func<TimeSpan, CancellationToken, Task> delayAsync,
        CancellationToken ct,
        TimeSpan? maxTotalWaitOverride = null)
    {
        TimeSpan maxTotal = maxTotalWaitOverride ?? TimeSpan.FromSeconds(30);
        long maxEndTicks = utcNowProvider().Add(maxTotal).Ticks;
        for (int iter = 0; iter < 32; iter++)
        {
            ct.ThrowIfCancellationRequested();
            long untilTicks = getUntilTicks();
            long effectiveUntil = Math.Min(untilTicks, maxEndTicks);
            long nowTicks = utcNowProvider().Ticks;
            if (effectiveUntil <= nowTicks) break;
            var wait = TimeSpan.FromTicks(effectiveUntil - nowTicks);
            if (wait > TimeSpan.FromSeconds(15)) wait = TimeSpan.FromSeconds(15);
            await delayAsync(wait, ct);
        }
    }

    private Task WaitIfGloballyThrottledAsync(CancellationToken ct)
        => WaitIfGloballyThrottledCoreAsync(
            () => Interlocked.Read(ref _globalThrottleUntilTicks),
            () => DateTime.UtcNow,
            (span, token) => Task.Delay(span, token),
            ct);

    private void TriggerGlobalThrottle(int delayMs)
    {
        long targetTicks = DateTime.UtcNow.AddMilliseconds(delayMs).Ticks;
        long current;
        do
        {
            current = Interlocked.Read(ref _globalThrottleUntilTicks);
            if (current >= targetTicks) return;
        } while (Interlocked.CompareExchange(ref _globalThrottleUntilTicks, targetTicks, current) != current);
    }

    internal async Task<(bool Success, string? LastError, bool IsAuthFatal)> ExecuteWithRetryAsync(
        Func<CancellationToken, Task> action,
        Func<CancellationToken, Task> reconnect,
        string targetName,
        Action<string> log,
        CancellationToken ct,
        Action<string>? onThrottleDetected = null,
        int? retryDelayOverrideMs = null,
        Action<string, ConcurrencyErrorSeverity>? onThrottleDetectedWithSeverity = null,
        Action<bool>? onReconnectStateChanged = null)
    {
        var r = await ExecuteWithRetryDetailedAsync(
            action, reconnect, targetName, log, ct,
            onThrottleDetected, retryDelayOverrideMs, onThrottleDetectedWithSeverity, onReconnectStateChanged);
        return (r.Success, r.LastError, r.IsAuthFatal);
    }

    internal async Task<RetryExecutionResult> ExecuteWithRetryDetailedAsync(
        Func<CancellationToken, Task> action,
        Func<CancellationToken, Task> reconnect,
        string targetName,
        Action<string> log,
        CancellationToken ct,
        Action<string>? onThrottleDetected = null,
        int? retryDelayOverrideMs = null,
        Action<string, ConcurrencyErrorSeverity>? onThrottleDetectedWithSeverity = null,
        Action<bool>? onReconnectStateChanged = null,
        Func<CancellationToken, Task>? waitIfGloballyThrottledAsync = null,
        Func<bool>? shouldAbortReconnectForLimit = null,
        Func<bool>? isClientConnected = null,
        Action? onRetryAttempt = null,
        Action? onReconnectAttempt = null,
        Func<bool>? shouldReconnectForModeSwitch = null,
        Action? onModeSwitchReconnectCompleted = null)
    {
        void EmitThrottle(string reason, ConcurrencyErrorSeverity severity)
        {
            if (severity == ConcurrencyErrorSeverity.None) return;
            onThrottleDetected?.Invoke(reason);
            onThrottleDetectedWithSeverity?.Invoke(reason, severity);
        }

        const int maxRetries = 4;
        string? lastError = null;
        bool isCurrentlyReconnecting = false;

        async Task<(bool Connected, RetryExecutionResult? TerminalResult, string? ReconnectError)> RunManagedReconnectStepAsync(int currentAttempt)
        {
            if (waitIfGloballyThrottledAsync != null) await waitIfGloballyThrottledAsync(ct);

            if (shouldAbortReconnectForLimit?.Invoke() == true)
            {
                log($"[再接続中止・並列縮退] {targetName}: 並列上限縮小により余剰ワーカーを安全退出させ、他ワーカーへジョブを引き継ぎます。");
                return (false, new RetryExecutionResult(false, "並列上限縮小により他ワーカーへ再配分", IsAuthFatal: false, IsSecurityRejected: false, AbortedByLimitForRequeue: true), null);
            }

            isCurrentlyReconnecting = true;
            onReconnectStateChanged?.Invoke(true);
            onReconnectAttempt?.Invoke();
            try
            {
                await reconnect(ct);
                isCurrentlyReconnecting = false;
                onReconnectStateChanged?.Invoke(false);
                return (true, null, null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception recEx)
            {
                var recAuth = FindRemoteAuthenticationException(recEx);
                if (recAuth != null || IsDefinitiveFtpAuthenticationFailure(recEx))
                {
                    string msg = recAuth?.Message ?? recEx.Message;
                    log($"[再接続・認証失敗] {targetName}: {msg}");
                    return (false, new RetryExecutionResult(false, msg, IsAuthFatal: true), msg);
                }
                if (TransferConcurrencyPolicy.IsSecurityRejectionConnectError(recEx))
                {
                    log($"[再接続・セキュリティ拒否] {targetName}: {recEx.Message}");
                    return (false, new RetryExecutionResult(false, recEx.Message, IsAuthFatal: false, IsSecurityRejected: true), recEx.Message);
                }
                var recSev = TransferConcurrencyPolicy.ClassifyConcurrencyError(recEx);
                if (recSev != ConcurrencyErrorSeverity.None)
                {
                    EmitThrottle($"再接続時の接続制限 ({recEx.Message})", recSev);
                    if (!retryDelayOverrideMs.HasValue || retryDelayOverrideMs.Value > 0)
                    {
                        TriggerGlobalThrottle(retryDelayOverrideMs.HasValue ? Math.Max(0, retryDelayOverrideMs.Value) : 3000);
                    }
                    log($"[再接続・接続制限検知] {targetName}: {recEx.Message}");
                }
                else
                {
                    log($"[再接続一時失敗] {targetName}: {recEx.Message}");
                }
                return (false, null, recEx.Message);
            }
        }

        // P2-01 (v1.7.4): 圧縮解除による再接続要求を単一試行ではなく接続切り替え処理全体の状態として保持する。
        // 初回再接続に失敗して未接続状態へ遷移した後、次回再試行で通常接続に成功した場合も移行完了通知を確実に発火させる。
        bool modeSwitchPending = false;
        for (int attempt = 0; attempt <= maxRetries; attempt++)
        {
            if (attempt > 0) onRetryAttempt?.Invoke();
            bool waitedThrottleOnThisAttempt = false;

            if (!modeSwitchPending && shouldReconnectForModeSwitch?.Invoke() == true)
            {
                modeSwitchPending = true;
            }
            // P2-02 (v1.5.4): 試行開始時に未接続状態またはモード切替保留中であれば、必ず共通の再接続パイプラインを通す
            if ((isClientConnected != null && !isClientConnected()) || modeSwitchPending)
            {
                waitedThrottleOnThisAttempt = true;
                var (reconnected, terminal, recErr) = await RunManagedReconnectStepAsync(attempt);
                if (terminal != null) return terminal;
                if (!reconnected)
                {
                    lastError = recErr ?? lastError ?? "サーバーへの再接続に失敗しました";
                    if (attempt == maxRetries)
                    {
                        log($"[失敗・再接続不能] {targetName}: {lastError}");
                        return new RetryExecutionResult(false, lastError, IsAuthFatal: false);
                    }
                    int recBackoff = retryDelayOverrideMs.HasValue
                        ? Math.Max(0, retryDelayOverrideMs.Value)
                        : 1000 * (1 << attempt) + Random.Shared.Next(150, 650);
                    if (recBackoff > 0) await Task.Delay(recBackoff, ct);
                    continue;
                }
                if (modeSwitchPending)
                {
                    modeSwitchPending = false;
                    onModeSwitchReconnectCompleted?.Invoke();
                }
            }

            // P2-02 (v1.5.5): 再接続の有無にかかわらず、接続済み HTTP (S3/WebDAV) の 429/503 再試行を含む
            // すべての再試行直前に最新の共有グローバル待機期限を必ず確認する（同一試行内での重複待機は回避）
            if (attempt > 0 && !waitedThrottleOnThisAttempt && waitIfGloballyThrottledAsync != null)
            {
                await waitIfGloballyThrottledAsync(ct);
            }

            try
            {
                await action(ct);
                if (isCurrentlyReconnecting)
                {
                    isCurrentlyReconnecting = false;
                    onReconnectStateChanged?.Invoke(false);
                }
                return new RetryExecutionResult(true, null, false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var remoteAuthEx = FindRemoteAuthenticationException(ex);
                if (remoteAuthEx != null || IsDefinitiveFtpAuthenticationFailure(ex))
                {
                    return new RetryExecutionResult(false, remoteAuthEx?.Message ?? ex.Message, IsAuthFatal: true);
                }

                if (ex is NonRetryableTransferException nonRetryEx)
                {
                    log($"[安全停止・自動再試行禁止 ({nonRetryEx.Outcome})] {targetName}: {nonRetryEx.Message}");
                    return new RetryExecutionResult(false, nonRetryEx.Message, IsAuthFatal: false);
                }

                if (TransferConcurrencyPolicy.IsSecurityRejectionConnectError(ex))
                {
                    log($"[安全停止・セキュリティ検証拒否] {targetName}: {ex.Message}");
                    return new RetryExecutionResult(false, ex.Message, IsAuthFatal: false, IsSecurityRejected: true);
                }

                var remoteRejEx = FindRemoteProtocolRejectionException(ex);
                if (remoteRejEx != null)
                {
                    string sc = (remoteRejEx.StatusCode ?? "").Trim();
                    if (sc is "429" or "503")
                    {
                        var httpSev = TransferConcurrencyPolicy.ClassifyConcurrencyError(ex);
                        if (httpSev == ConcurrencyErrorSeverity.None)
                            httpSev = sc == "429" ? ConcurrencyErrorSeverity.ConfirmedServerLimit : ConcurrencyErrorSeverity.TemporaryCongestion;
                        EmitThrottle($"HTTP {sc} レート制限", httpSev);
                        if (attempt < maxRetries)
                        {
                            int rateDelay = retryDelayOverrideMs.HasValue
                                ? Math.Max(0, retryDelayOverrideMs.Value)
                                : 1500 * (1 << attempt) + Random.Shared.Next(150, 600);
                            if (rateDelay > 0) TriggerGlobalThrottle(Math.Min(rateDelay, 8000));
                            log($"[HTTP {sc} レート制限・スロットリング] {targetName} ({rateDelay}ms待機)");
                            if (rateDelay > 0) await Task.Delay(rateDelay, ct);
                            continue;
                        }
                    }
                    log($"[失敗・サーバー拒否 ({remoteRejEx.StatusCode})] {targetName}: {remoteRejEx.Message}");
                    return new RetryExecutionResult(false, remoteRejEx.Message, IsAuthFatal: false);
                }

                var ftpEx = FindFtpCommandException(ex);
                string? code = ftpEx?.CompletionCode;
                lastError = ftpEx != null ? $"{code}: {ftpEx.Message}" : ex.Message;

                if (code == "530")
                {
                    return new RetryExecutionResult(false, lastError, IsAuthFatal: true);
                }

                if (ex is FileNotFoundException)
                {
                    log($"[失敗・送信元不在] {targetName}: {lastError}");
                    return new RetryExecutionResult(false, lastError, IsAuthFatal: false);
                }

                if (code == "550")
                {
                    log($"[スキップ 550] {targetName}: {ftpEx!.Message}");
                    return new RetryExecutionResult(false, lastError, IsAuthFatal: false);
                }

                // P2-05 (v1.5.3): FTP 421 も無条件に ConfirmedServerLimit とせず、メッセージ内容に応じて厳密分類する
                var errSeverity = TransferConcurrencyPolicy.ClassifyConcurrencyError(ex);

                if (attempt == maxRetries)
                {
                    if (errSeverity != ConcurrencyErrorSeverity.None)
                    {
                        EmitThrottle(code == "421" ? $"FTP 421 ({lastError})" : "接続数・レート制限 (最終試行)", errSeverity);
                    }
                    log($"[失敗] {targetName}: {lastError}");
                    return new RetryExecutionResult(false, lastError, IsAuthFatal: false);
                }

                int baseMs = code == "421" ? 3000 : 1000;
                int delayMs = retryDelayOverrideMs.HasValue
                    ? Math.Max(0, retryDelayOverrideMs.Value)
                    : baseMs * (1 << attempt) + Random.Shared.Next(150, 650);

                if (errSeverity != ConcurrencyErrorSeverity.None)
                {
                    EmitThrottle(code == "421" ? $"FTP 421 ({lastError})" : "接続数・レート制限", errSeverity);
                    if (delayMs > 0) TriggerGlobalThrottle(Math.Min(delayMs, 8000));
                    log($"[接続制限・スロットリング] {targetName} ({delayMs}ms待機) - {lastError}");
                }
                else
                {
                    log($"[リトライ {attempt + 1}/{maxRetries}] {targetName} ({delayMs}ms待機) - {lastError}");
                }

                if (delayMs > 0) await Task.Delay(delayMs, ct);
                var (_, postRecTerminal, postRecErr) = await RunManagedReconnectStepAsync(attempt);
                if (postRecTerminal != null) return postRecTerminal;
                if (!string.IsNullOrWhiteSpace(postRecErr)) lastError = postRecErr;
            }
        }

        return new RetryExecutionResult(false, lastError, IsAuthFatal: false);
    }

    private static FtpCommandException? FindFtpCommandException(Exception ex)
    {
        Exception? cur = ex;
        while (cur != null)
        {
            if (cur is FtpCommandException ftpEx) return ftpEx;
            cur = cur.InnerException;
        }
        return null;
    }

    /// <summary>
    /// ユーザー手入力パス（パスバー・ブックマーク初期パス）の正規化。
    /// 危険な制御文字（CR / LF / NUL）は拒否する。
    /// </summary>
    public static string NormalizeRemotePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/";
        if (path.Any(c => c is '\r' or '\n' or '\0'))
        {
            throw new ArgumentException("リモートパスに使用できない制御文字（改行・NUL）が含まれています。", nameof(path));
        }
        string cleaned = path.Trim();
        if (cleaned.Length == 0) return "/";
        string normalized = cleaned.Replace('\\', '/');
        if (!normalized.StartsWith('/')) normalized = "/" + normalized;
        while (normalized.Length > 1 && normalized.EndsWith('/'))
            normalized = normalized[..^1];
        return normalized;
    }

    /// <summary>
    /// P2-12: サーバーから取得した正確なファイル／フォルダパスを改変せず検証する。
    /// 末尾空白やバックスラッシュを含む Linux パスを別ファイルへ誤変換しないよう Replace/Trim を行わない。
    /// </summary>
    public static string ValidateExactRemotePath(string path)
    {
        if (string.IsNullOrEmpty(path)) return "/";
        if (path.Any(c => c is '\r' or '\n' or '\0'))
        {
            throw new ArgumentException("リモートパスに使用できない制御文字（改行・NUL）が含まれています。", nameof(path));
        }
        string exact = path.StartsWith('/') ? path : "/" + path;
        while (exact.Length > 1 && exact.EndsWith('/'))
            exact = exact[..^1];
        return exact;
    }

    /// <summary>
    /// P2-14: Directory.Exists/File.Exists を使わず直接 File.GetAttributes を呼び出し、
    /// 確実な不存在（FileNotFound/DirectoryNotFound）以外の属性取得不能はすべて例外送出（フェイルクローズ）する。
    /// </summary>
    private static bool IsReparsePointStrict(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// P1-05 / P2-14: ドライブルートまたは UNC 共有ルートから対象パスまでの全親階層へ直接 File.GetAttributes を実行し、
    /// 確実な不存在以外（アクセス拒否・破損リンク等）はすべてフェイルクローズで遮断する。
    /// </summary>
    internal static string NormalizeDirectoryPathPreservingRoot(string path)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    internal static string EnsureTrailingDirectorySeparator(string path)
        => Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;

    public static void ValidateNoReparsePointFromRoot(string targetPath)
    {
        string fullTarget = NormalizeDirectoryPathPreservingRoot(targetPath);
        string? fsRoot = Path.GetPathRoot(fullTarget);
        if (string.IsNullOrWhiteSpace(fsRoot))
        {
            throw new InvalidOperationException($"パスのルートを解決できないため安全停止しました: {targetPath}");
        }

        string current = fsRoot;
        string remainder = fullTarget.Length > fsRoot.Length ? fullTarget[fsRoot.Length..] : "";
        foreach (string seg in remainder.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, seg);
            FileAttributes attrs;
            try
            {
                attrs = File.GetAttributes(current);
            }
            catch (FileNotFoundException)
            {
                break;
            }
            catch (DirectoryNotFoundException)
            {
                break;
            }
            catch (Exception ex)
            {
                throw new IOException($"パスの属性を確認できないため安全のためブロックしました: {current} ({ex.Message})", ex);
            }

            if ((attrs & FileAttributes.ReparsePoint) != 0 &&
                !PlatformServices.PathService.IsAllowedOsSystemSymlink(current))
            {
                throw new InvalidOperationException($"ジャンクション／シンボリックリンク経由の操作をブロックしました: {current}");
            }
        }
    }

    public static void ValidateNoReparsePointInPathHierarchy(string baseDir, string targetPath)
    {
        string fullBase = NormalizeDirectoryPathPreservingRoot(baseDir);
        string fullTarget = NormalizeDirectoryPathPreservingRoot(targetPath);
        string baseWithSep = EnsureTrailingDirectorySeparator(fullBase);

        if (!string.Equals(fullTarget, fullBase, StringComparison.OrdinalIgnoreCase) &&
            !fullTarget.StartsWith(baseWithSep, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"安全でない保存先パスをブロックしました: {targetPath}");
        }

        ValidateNoReparsePointFromRoot(fullTarget);
    }

    internal static string ComputeShortDeterministicHash(string text)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(hash).ToLowerInvariant()[..8];
    }

    /// <summary>
    /// P1-01: 親ディレクトリの大文字・小文字違い（/App/config.php vs /app/config.php）、
    /// ファイル名の大文字・小文字違い、および所有権マップ上の別リモートファイル衝突
    /// （例: data:a.csv -> data_a_1b1330a5.csv と通常ファイル data_a_1b1330a5.csv の衝突）をすべて検出し、
    /// 衝突しない決定論的な保存先パスへ安全に分離する。
    /// </summary>
    /// <summary>
    /// P1-01 / P2-03:
    /// ・同一リモートファイル(expectedSourceKey)の確定済み既存保存先が同じローカル基準ディレクトリ配下にあれば即再利用（別名増殖を防止）
    /// ・親ディレクトリの大文字・小文字衝突（/App vs /app）、ファイル名の大小文字衝突、
    ///   および所有権マップ上の別リモートファイル衝突（変換ハッシュ名と通常ファイル名の一致含む）を検出して安全分離
    /// ・全代替パスが衝突した場合や検証不能時は元パスへ戻さず必ず IOException で安全停止する
    /// </summary>
    /// <summary>
    /// P1-01 / P2-03 / P2-05 / P2-07:
    /// ・「..report.csv」等の正常なファイル名を親ディレクトリ脱出(..)と誤認せず必ず所有権検証を通す
    /// ・実際に基準フォルダ外へ脱出するパスは元パスへ戻さず必ず IOException で安全停止する
    /// ・DownloadOwnershipIndex による O(1) 逆引きで同一リモートファイルの既存代替パスを再利用
    /// ・転送開始時に不存在(candidateExistedBeforeDownload=false)だった保存先へ外部アプリがファイルを作成した場合は
    ///   衝突として検出し、別名保存へ安全分離する
    /// </summary>
    internal static string ResolveDownloadLocalPathWithOwnershipMap(
        string localBaseDir,
        string candidateLocalPath,
        string remoteFullPath,
        string expectedSourceKey,
        bool wasTransformed,
        DownloadOwnershipIndex? ownershipIndex,
        bool candidateExistedBeforeDownload = true,
        ICollection<string>? detectedExternalConflictPaths = null,
        IReadOnlySet<string>? preexistingLocalPathsAtStart = null,
        DirectoryEntryLookupCache? dirLookupCache = null)
    {
        if (string.IsNullOrWhiteSpace(candidateLocalPath))
        {
            throw new ArgumentException("Local path cannot be empty.", nameof(candidateLocalPath));
        }

        string fullBase = NormalizeDirectoryPathPreservingRoot(localBaseDir);
        string fullCand = Path.GetFullPath(candidateLocalPath);
        string relPath = Path.GetRelativePath(fullBase, fullCand);

        // P1-01: 親ディレクトリ移動(..)と「..report.csv」等の正常ファイル名を厳密に区別し、脱出パスは必ず拒否する
        bool escapesBase =
            Path.IsPathRooted(relPath) ||
            relPath == ".." ||
            relPath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            relPath.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);

        if (string.IsNullOrEmpty(relPath) || relPath == "." || escapesBase)
        {
            throw new IOException($"安全でない保存先パスをブロックしました: {fullCand}");
        }

        string[] segs = relPath.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
        if (segs.Length == 0)
        {
            throw new IOException($"安全でない保存先パスをブロックしました: {fullCand}");
        }

        // 1. P2-02: 親ディレクトリ階層ごとにリモートフォルダ⇔ローカルフォルダの対応を検査
        //    （大文字小文字差異 /App vs /app に加え、サニタイズ変換衝突 /data:a vs /data_a_4abbbad1 も分離）
        string currentDir = fullBase;
        string? parsedResourceKey = null;
        string[] rawRemoteDirSegs = Array.Empty<string>();
        if (DownloadPathOwnershipMap.TrySplitSourceKey(expectedSourceKey, out string rkSplit, out string remotePathSplit))
        {
            parsedResourceKey = rkSplit;
            var splitSegs = remotePathSplit
                .Replace("\r", "").Replace("\n", "").Replace("\0", "")
                .Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Where(s => s is not ("." or ".."))
                .ToArray();
            if (splitSegs.Length > 1) rawRemoteDirSegs = splitSegs[..^1];
        }
        else
        {
            var splitSegs = remoteFullPath
                .Replace("\r", "").Replace("\n", "").Replace("\0", "")
                .Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Where(s => s is not ("." or ".."))
                .ToArray();
            if (splitSegs.Length > 1) rawRemoteDirSegs = splitSegs[..^1];
        }

        int localDirDepth = segs.Length - 1;
        // P1-01 (v0.9.2): S3 バケット指定や WebDAV ベースパス指定では正規リモートパス(rawRemoteDirSegs)の方が
        // ローカル相対階層(localDirDepth)より先頭プレフィックス分だけ深い。先頭プレフィックスを初期値として引き継ぐことで、
        // DownloadOwnershipIndex の階層別フォルダ所有権(例: /prod/app)と 100% 一致させる。
        int remotePrefixOffset = rawRemoteDirSegs.Length >= localDirDepth
            ? rawRemoteDirSegs.Length - localDirDepth
            : 0;
        string remoteDirPrefix = remotePrefixOffset > 0
            ? "/" + string.Join("/", rawRemoteDirSegs.Take(remotePrefixOffset))
            : "";
        for (int i = 0; i < localDirDepth; i++)
        {
            string expectedDirName = segs[i];
            string rawRemoteSeg = (rawRemoteDirSegs.Length >= localDirDepth)
                ? rawRemoteDirSegs[remotePrefixOffset + i]
                : expectedDirName;
            remoteDirPrefix += "/" + rawRemoteSeg;
            string remoteDirKey = !string.IsNullOrWhiteSpace(parsedResourceKey)
                ? DownloadPathOwnershipMap.BuildSourceKey(parsedResourceKey, remoteDirPrefix)
                : remoteDirPrefix;

            string? existingMappedDir = ownershipIndex?.TryFindConfirmedLocalDirForRemoteDir(remoteDirKey, currentDir);
            if (!string.IsNullOrEmpty(existingMappedDir) && !File.Exists(existingMappedDir))
            {
                currentDir = existingMappedDir;
                continue;
            }

            string nextDir = Path.Combine(currentDir, expectedDirName);

            bool HasLocalDirConflict(string testDir, string expectedLeaf)
            {
                string normTestDir = DownloadPathOwnershipMap.NormalizeLocalKey(testDir);
                // P2-02 (v0.7.32): ディスク上に同名の通常ファイルが実在する場合はフォルダ作成不可のため衝突として分離する
                if (File.Exists(testDir))
                {
                    return true;
                }
                // v1.1.1: Linux 等の大文字小文字区別FSでも通常ファイル(/App)とフォルダ(/app)の衝突を確実に検知・分離する
                if (ownershipIndex != null &&
                    (ownershipIndex.HasDifferentRemoteDirOwner(normTestDir, remoteDirKey) ||
                     ownershipIndex.Entries.ContainsKey(normTestDir)))
                {
                    return true;
                }
                if (dirLookupCache != null)
                {
                    if (dirLookupCache.TryGetActualDirectoryNameCaseInsensitive(currentDir, expectedLeaf, out string? actualDir) &&
                        !string.IsNullOrEmpty(actualDir) &&
                        !string.Equals(actualDir, expectedLeaf, StringComparison.Ordinal))
                    {
                        return true;
                    }
                    if (dirLookupCache.TryGetActualFileNameCaseInsensitive(currentDir, expectedLeaf, out _))
                    {
                        return true;
                    }
                }
                else if (Directory.Exists(currentDir))
                {
                    var ciOpts = new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive };
                    string? actualDirOnDisk = Directory.EnumerateDirectories(currentDir, expectedLeaf, ciOpts)
                        .Select(Path.GetFileName)
                        .FirstOrDefault(n => string.Equals(n, expectedLeaf, StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrEmpty(actualDirOnDisk) &&
                        !string.Equals(actualDirOnDisk, expectedLeaf, StringComparison.Ordinal))
                    {
                        return true;
                    }
                    bool caseInsensitiveFileExists = Directory.EnumerateFiles(currentDir, expectedLeaf, ciOpts)
                        .Select(Path.GetFileName)
                        .Any(n => string.Equals(n, expectedLeaf, StringComparison.OrdinalIgnoreCase));
                    if (caseInsensitiveFileExists)
                    {
                        return true;
                    }
                }
                return false;
            }

            if (HasLocalDirConflict(nextDir, expectedDirName))
            {
                string dirHash = ComputeShortDeterministicHash(remoteDirKey);
                string firstAltLeaf = BuildBoundedDirectoryNameWithSuffix(expectedDirName, $"_{dirHash}");
                string firstAltDir = Path.Combine(currentDir, firstAltLeaf);
                if (!HasLocalDirConflict(firstAltDir, firstAltLeaf))
                {
                    nextDir = firstAltDir;
                }
                else
                {
                    string? chosenAlt = null;
                    for (int n = 2; n < 10000; n++)
                    {
                        string altLeaf = BuildBoundedDirectoryNameWithSuffix(expectedDirName, $"_{dirHash}_{n}");
                        string altDir = Path.Combine(currentDir, altLeaf);
                        if (!HasLocalDirConflict(altDir, altLeaf))
                        {
                            chosenAlt = altDir;
                            break;
                        }
                    }
                    nextDir = chosenAlt ?? throw new IOException($"衝突しないローカルフォルダ名を確保できませんでした: {remoteDirPrefix}");
                }
            }
            currentDir = nextDir;
        }

        string expectedFileName = segs[^1];
        string resolvedCandidate = Path.Combine(currentDir, expectedFileName);
        DownloadPathOwnershipMap.ValidateNotProtectedFtpdxSafetyFilePath(resolvedCandidate);
        string normResolvedCandidate = DownloadPathOwnershipMap.NormalizeLocalKey(resolvedCandidate);
        var ownershipMap = ownershipIndex?.Entries;

        bool IsTrustedPreexistingAtStart(string normalizedPath)
        {
            if (preexistingLocalPathsAtStart == null) return false;
            if (!candidateExistedBeforeDownload &&
                string.Equals(normalizedPath, normResolvedCandidate, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            return preexistingLocalPathsAtStart.Contains(normalizedPath);
        }

        // P1-05 / P2-03 / P2-05 / P2-01: 逆引き辞書を用いて O(1) で同一リモートファイルの確定済み既存保存先を再利用
        // (ネットワークドライブ Z:\ と UNC \\NAS\share\ の両表記でも正規化キー比較で一致。
        //  preexistingLocalPathsAtStart 指定時は転送開始前から実在していた確定済み保存先のみ再利用する)
        if (candidateExistedBeforeDownload && ownershipIndex != null && !string.IsNullOrWhiteSpace(expectedSourceKey))
        {
            var prevPaths = ownershipIndex.GetConfirmedPathsForSource(expectedSourceKey);
            if (prevPaths != null)
            {
                string canonicalCurDir = DownloadPathOwnershipMap.NormalizeLocalKey(currentDir);
                foreach (string prevPath in prevPaths)
                {
                    string? rawParent = Path.GetDirectoryName(prevPath);
                    if (string.IsNullOrEmpty(rawParent)) continue;
                    string canonicalParent = DownloadPathOwnershipMap.NormalizeLocalKey(rawParent);
                    if (string.Equals(canonicalParent, canonicalCurDir, StringComparison.OrdinalIgnoreCase))
                    {
                        string localProjected = Path.Combine(currentDir, Path.GetFileName(prevPath));
                        string normProjected = DownloadPathOwnershipMap.NormalizeLocalKey(localProjected);
                        if (preexistingLocalPathsAtStart != null &&
                            !IsTrustedPreexistingAtStart(prevPath) &&
                            !IsTrustedPreexistingAtStart(normProjected))
                        {
                            continue;
                        }
                        if (!Directory.Exists(localProjected) && (File.Exists(localProjected) || File.Exists(prevPath)))
                        {
                            DownloadPathOwnershipMap.ValidateNotProtectedFtpdxSafetyFilePath(localProjected);
                            return localProjected;
                        }
                    }
                }
            }
        }

        bool HasConflictAt(string pathToTest, bool isTransformedCandidate, bool allowPreexistingAtStart)
        {
            if (DownloadPathOwnershipMap.IsProtectedFtpdxSafetyFilePath(pathToTest))
            {
                return true;
            }

            // P2-02 (v0.7.32) / v1.1.1: ディスク上または所有権マップ上に同名フォルダ(大文字小文字違い含む)が存在する場合は別名へ分離する
            if (Directory.Exists(pathToTest))
            {
                return true;
            }

            bool existsOnDisk = File.Exists(pathToTest);
            string normKey = DownloadPathOwnershipMap.NormalizeLocalKey(pathToTest);
            if (ownershipIndex != null && ownershipIndex.HasDifferentRemoteDirOwner(normKey, ""))
            {
                return true;
            }
            string? checkParentDir = Path.GetDirectoryName(pathToTest);
            string checkLeafName = Path.GetFileName(pathToTest);
            if (!string.IsNullOrEmpty(checkParentDir) && !string.IsNullOrEmpty(checkLeafName))
            {
                if (dirLookupCache != null)
                {
                    if (dirLookupCache.TryGetActualDirectoryNameCaseInsensitive(checkParentDir, checkLeafName, out _))
                    {
                        return true;
                    }
                }
                else if (Directory.Exists(checkParentDir))
                {
                    var ciOpts = new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive };
                    if (Directory.EnumerateDirectories(checkParentDir, checkLeafName, ciOpts)
                        .Select(Path.GetFileName)
                        .Any(n => string.Equals(n, checkLeafName, StringComparison.OrdinalIgnoreCase)))
                    {
                        return true;
                    }
                }
            }
            if (ownershipMap != null && ownershipMap.TryGetValue(normKey, out var entry))
            {
                if (string.Equals(entry.SourceKey, DownloadPathOwnershipMap.ExternalFileOwnerSentinel, StringComparison.Ordinal))
                {
                    // P1-02: 過去に外部アプリ作成ファイルとして保護したパスは、実ファイルが存在する限り衝突として別名保存へ分離する
                    return existsOnDisk;
                }
                if (DownloadPathOwnershipMap.IsExactTrustedOwnerMatch(entry.SourceKey, expectedSourceKey))
                {
                    // P1-04: 未確定の所有権予約(Confirmed=false)しかないパスに実ファイルが存在する場合、
                    // 予約直後の強制終了後に外部アプリが作成した別ファイルの可能性があるため衝突として保護する
                    if (!entry.Confirmed && existsOnDisk)
                    {
                        if (!allowPreexistingAtStart)
                        {
                            detectedExternalConflictPaths?.Add(normKey);
                        }
                        return true;
                    }
                    // P1-02 / P2-01: 過去の所有権が一致していても、今回の転送開始時に不存在だった保存先に
                    // 外部アプリが新規ファイルを作成した場合は衝突として保護し、古い確定済み所有権を無効化対象へ記録する
                    if (!allowPreexistingAtStart && existsOnDisk)
                    {
                        detectedExternalConflictPaths?.Add(normKey);
                        return true;
                    }
                    return false;
                }
                return true; // 別のリモートファイルが所有または予約中 -> 衝突!（他ファイルの正常所有権は無効化しない）
            }

            if (!existsOnDisk) return false;

            // P2-07 / P1-02: 転送開始時点に存在しなかった保存先（または代替探索先）へ外部アプリが新規作成した未登録ファイルは衝突として保護
            if (!allowPreexistingAtStart)
            {
                if (!candidateExistedBeforeDownload)
                {
                    detectedExternalConflictPaths?.Add(normKey);
                }
                return true;
            }

            // P1-01: ベースJSON欠落の区別不能な移行環境では、所有権不明の既存ファイルへの無確認上書きを禁止し別名保存へ分離
            if (ownershipIndex?.StrictUntrackedExistingProtection == true) return true;

            // 変換・ハッシュ付与された代替名なら無関係な既存ファイルへの上書きを禁止
            if (isTransformedCandidate) return true;

            // 大文字・小文字のみ異なる別ファイルなら衝突
            string? pDir = Path.GetDirectoryName(pathToTest);
            string fName = Path.GetFileName(pathToTest);
            if (!string.IsNullOrEmpty(pDir))
            {
                string? actualOnDisk = null;
                if (dirLookupCache != null)
                {
                    dirLookupCache.TryGetActualFileNameCaseInsensitive(pDir, fName, out actualOnDisk);
                }
                else if (Directory.Exists(pDir))
                {
                    actualOnDisk = Directory.EnumerateFiles(pDir, fName, new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive })
                        .Select(Path.GetFileName)
                        .FirstOrDefault(n => string.Equals(n, fName, StringComparison.OrdinalIgnoreCase));
                }
                if (!string.IsNullOrEmpty(actualOnDisk) &&
                    !string.Equals(actualOnDisk, fName, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        if (!HasConflictAt(resolvedCandidate, wasTransformed, allowPreexistingAtStart: candidateExistedBeforeDownload))
        {
            return resolvedCandidate;
        }

        // 衝突を検知した場合: 255文字制限を超えない安全な長さでハッシュ・連番付き代替名を探索
        // P2-01: 代替パスが転送開始時点から既に実在していた正常な確定済み保存先である場合は
        // allowPreexistingAtStart=true として正当に再利用し、誤って外部ファイル扱いしない
        string pathHash = ComputeShortDeterministicHash(expectedSourceKey);

        string firstAlt = Path.Combine(currentDir, BuildBoundedFileNameWithSuffix(expectedFileName, $"_{pathHash}"));
        bool firstAltExistedAtStart = IsTrustedPreexistingAtStart(DownloadPathOwnershipMap.NormalizeLocalKey(firstAlt));
        if (!HasConflictAt(firstAlt, isTransformedCandidate: true, allowPreexistingAtStart: firstAltExistedAtStart))
        {
            return firstAlt;
        }

        for (int n = 2; n < 10000; n++)
        {
            string nextAlt = Path.Combine(currentDir, BuildBoundedFileNameWithSuffix(expectedFileName, $"_{pathHash}_{n}"));
            bool nextAltExistedAtStart = IsTrustedPreexistingAtStart(DownloadPathOwnershipMap.NormalizeLocalKey(nextAlt));
            if (!HasConflictAt(nextAlt, isTransformedCandidate: true, allowPreexistingAtStart: nextAltExistedAtStart))
            {
                return nextAlt;
            }
        }

        throw new IOException($"衝突しないローカル保存先を確保できませんでした（既存ファイル保護のため中止）: {remoteFullPath}");
    }

    internal static string ResolveDownloadLocalPathWithOwnershipMap(
        string localBaseDir,
        string candidateLocalPath,
        string remoteFullPath,
        string expectedSourceKey,
        bool wasTransformed,
        Dictionary<string, DownloadOwnershipEntry>? ownershipMap,
        bool candidateExistedBeforeDownload = true)
    {
        var idx = ownershipMap != null ? DownloadOwnershipIndex.BuildFrom(ownershipMap) : null;
        return ResolveDownloadLocalPathWithOwnershipMap(
            localBaseDir, candidateLocalPath, remoteFullPath, expectedSourceKey, wasTransformed, idx, candidateExistedBeforeDownload);
    }

    internal static string ResolveDownloadLocalPathForDisk(
        string localBaseDir,
        string candidateLocalPath,
        string remoteFullPath,
        string resourceKey = "",
        bool wasTransformed = false)
    {
        var fullIndex = DownloadPathOwnershipMap.LoadSnapshotIndexStrict();
        string expectedSourceKey = DownloadPathOwnershipMap.BuildSourceKey(resourceKey, remoteFullPath);
        return ResolveDownloadLocalPathWithOwnershipMap(
            localBaseDir, candidateLocalPath, remoteFullPath, expectedSourceKey, wasTransformed, fullIndex);
    }

    /// <summary>
    /// P2-02: バックアップ保存先をフォルダ階層マッパーとファイル重複排除で一意解決する。
    /// /App/config.php vs /app/index.php や /data:a/config.php vs /data_a_4abbbad1/index.php が
    /// 同一ローカルフォルダへ統合されることを防止する。
    /// </summary>
    internal static string BuildUniqueBackupDestinationPath(
        string filesDir,
        string remotePath,
        RemoteDirectoryLocalPathMapper dirMapper,
        HashSet<string> usedBackupPaths,
        Action<string>? log,
        out bool renamedForWindows,
        string? fileSuffixTag = null)
    {
        string fullFilesDir = NormalizeDirectoryPathPreservingRoot(filesDir);
        string filesDirWithSep = EnsureTrailingDirectorySeparator(fullFilesDir);
        string mappedDir = dirMapper.ResolveLocalDirectoryForRemoteFile(
            remotePath, resourceKey: "", out bool dirRenamed, ownershipIndex: null, checkDiskCaseConflict: false);

        var rawSegments = remotePath
            .Replace("\r", "")
            .Replace("\n", "")
            .Replace("\0", "")
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(s => s is not ("." or ".."))
            .ToArray();
        string rawLeaf = rawSegments.Length > 0 ? rawSegments[^1] : "unnamed_file";
        string safeLeaf = SanitizeWindowsSegmentWithHash(rawLeaf, PlatformServices.PathService.GetPortableInvalidFileNameChars(), preserveExtension: true);
        string finalLeaf = !string.IsNullOrEmpty(fileSuffixTag)
            ? BuildBoundedFileNameWithSuffix(safeLeaf, fileSuffixTag)
            : safeLeaf;

        string candidateDest = Path.GetFullPath(Path.Combine(mappedDir, finalLeaf));
        if (!candidateDest.StartsWith(filesDirWithSep, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"安全でないバックアップ保存先パスをブロックしました: {remotePath}");
        }

        string uniqueDest = EnsureUniqueLocalPath(candidateDest, usedBackupPaths, log, remotePath, out _, null, "", dirMapper);
        renamedForWindows = dirRenamed ||
            !string.Equals(candidateDest, uniqueDest, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFileName(uniqueDest), rawLeaf, StringComparison.Ordinal);
        return uniqueDest;
    }

    private static string ApplyBatchDirectoryMapperToDownloadCandidate(
        string baseDir,
        string candidateLocalPath,
        string remoteFullPath,
        string resourceKey,
        RemoteDirectoryLocalPathMapper dirMapper,
        DownloadOwnershipIndex? ownershipIndex,
        out bool dirWasRenamed,
        string? remoteDirPrefixBase = null,
        DirectoryEntryLookupCache? dirLookupCache = null)
    {
        dirWasRenamed = false;
        if (string.IsNullOrWhiteSpace(baseDir) || string.IsNullOrWhiteSpace(candidateLocalPath))
        {
            return candidateLocalPath;
        }

        var rawRemoteSegs = remoteFullPath
            .Replace("\r", "").Replace("\n", "").Replace("\0", "")
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(s => s is not ("." or ".."))
            .ToArray();
        if (rawRemoteSegs.Length <= 1) return candidateLocalPath;

        string fullBase = NormalizeDirectoryPathPreservingRoot(baseDir);
        string fullCand = Path.GetFullPath(candidateLocalPath);
        string relPath = Path.GetRelativePath(fullBase, fullCand);
        if (Path.IsPathRooted(relPath) || relPath == ".." ||
            relPath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            relPath.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
        {
            return candidateLocalPath;
        }

        string[] localSegs = relPath.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
        if (localSegs.Length != rawRemoteSegs.Length)
        {
            return candidateLocalPath;
        }

        string mappedDir = dirMapper.ResolveLocalDirectoryForRemoteFile(
            remoteFullPath, resourceKey, out dirWasRenamed, ownershipIndex, checkDiskCaseConflict: true, remoteDirPrefixBase, dirLookupCache);
        return Path.Combine(mappedDir, localSegs[^1]);
    }

    internal static List<TransferJob> DeduplicateAndResolveDownloadCollisions(
        List<TransferJob> jobs,
        Action<string>? log,
        string resourceKey = "",
        DownloadOwnershipIndex? sharedOwnershipIndex = null,
        FtpConnectionInfo? connInfo = null,
        DirectoryEntryLookupCache? sharedDirLookupCache = null)
    {
        var seenRemote = new HashSet<string>(StringComparer.Ordinal);
        var usedLocal = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dirMappersByBase = new Dictionary<string, RemoteDirectoryLocalPathMapper>(StringComparer.OrdinalIgnoreCase);
        var resolved = new List<TransferJob>(jobs.Count);
        var ownershipIndex = sharedOwnershipIndex ?? (jobs.Count > 0 ? DownloadPathOwnershipMap.LoadSnapshotIndexStrict() : null);
        var dirLookupCache = sharedDirLookupCache ?? new DirectoryEntryLookupCache();
        string prefixBase = GetCanonicalRemotePrefixBase(connInfo);

        foreach (var j in jobs)
        {
            if (!seenRemote.Add(j.RemotePath)) continue;
            string baseDir = !string.IsNullOrWhiteSpace(j.LocalBaseDir)
                ? j.LocalBaseDir
                : (Path.GetDirectoryName(j.LocalPath) ?? "");
            string normBase = NormalizeDirectoryPathPreservingRoot(baseDir);
            if (!dirMappersByBase.TryGetValue(normBase, out var dirMapper))
            {
                dirMapper = new RemoteDirectoryLocalPathMapper(normBase);
                dirMappersByBase[normBase] = dirMapper;
            }

            string rawNormal = BuildSafeLocalPath(baseDir, j.RemotePath, out bool wasTransformed);
            string canonicalJobRemote = connInfo != null ? ToCanonicalRemotePath(connInfo, j.RemotePath) : j.RemotePath;
            string expectedSourceKey = DownloadPathOwnershipMap.BuildSourceKey(resourceKey, canonicalJobRemote);
            string mappedCand = ApplyBatchDirectoryMapperToDownloadCandidate(
                baseDir, j.LocalPath, j.RemotePath, resourceKey, dirMapper, ownershipIndex, out bool dirMapped, prefixBase, dirLookupCache);
            string diskSafe = ResolveDownloadLocalPathWithOwnershipMap(
                baseDir, mappedCand, j.RemotePath, expectedSourceKey, wasTransformed || dirMapped, ownershipIndex, dirLookupCache: dirLookupCache);
            string safeLocal = EnsureUniqueLocalPath(diskSafe, usedLocal, log, j.RemotePath, out bool wasBatchAliased, ownershipIndex, expectedSourceKey, dirMapper);
            bool isAlias = j.IsCollisionAlias || wasTransformed || dirMapped || wasBatchAliased ||
                !string.Equals(DownloadPathOwnershipMap.NormalizeLocalKey(safeLocal), DownloadPathOwnershipMap.NormalizeLocalKey(rawNormal), StringComparison.OrdinalIgnoreCase);
            resolved.Add((safeLocal == j.LocalPath && isAlias == j.IsCollisionAlias)
                ? j
                : j with { LocalPath = safeLocal, IsCollisionAlias = isAlias });
        }

        return resolved;
    }

    private static string EnsureUniqueLocalPath(
        string candidateLocalPath,
        HashSet<string> usedLocalPaths,
        Action<string>? log,
        string remotePath)
        => EnsureUniqueLocalPath(candidateLocalPath, usedLocalPaths, log, remotePath, out _, null, "");

    private static string EnsureUniqueLocalPath(
        string candidateLocalPath,
        HashSet<string> usedLocalPaths,
        Action<string>? log,
        string remotePath,
        out bool wasAliased,
        DownloadOwnershipIndex? ownershipIndex,
        string expectedSourceKey,
        RemoteDirectoryLocalPathMapper? dirMapper = null)
    {
        bool candidateBlockedByDir =
            (dirMapper != null && dirMapper.IsReservedDirectoryPath(candidateLocalPath)) ||
            Directory.Exists(candidateLocalPath);

        if (!candidateBlockedByDir && usedLocalPaths.Add(candidateLocalPath))
        {
            wasAliased = false;
            dirMapper?.RegisterReservedFilePath(candidateLocalPath);
            return candidateLocalPath;
        }

        wasAliased = true;
        string dir = Path.GetDirectoryName(candidateLocalPath) ?? "";
        string leafName = Path.GetFileName(candidateLocalPath);
        string deterministicHash = ComputeShortDeterministicHash(!string.IsNullOrWhiteSpace(expectedSourceKey) ? expectedSourceKey : remotePath);
        var ownershipMap = ownershipIndex?.Entries;

        bool IsSafeUnusedAlternative(string altPath)
        {
            if (usedLocalPaths.Contains(altPath)) return false;
            if (dirMapper != null && dirMapper.IsReservedDirectoryPath(altPath)) return false;
            if (Directory.Exists(altPath)) return false;
            if (DownloadPathOwnershipMap.IsProtectedFtpdxSafetyFilePath(altPath)) return false;

            string normAlt = DownloadPathOwnershipMap.NormalizeLocalKey(altPath);
            if (ownershipMap != null && ownershipMap.TryGetValue(normAlt, out var existingEntry))
            {
                return DownloadPathOwnershipMap.IsExactTrustedOwnerMatch(existingEntry.SourceKey, expectedSourceKey);
            }

            return !File.Exists(altPath);
        }

        string hashedCandidate = Path.Combine(dir, BuildBoundedFileNameWithSuffix(leafName, $"_{deterministicHash}"));
        if (IsSafeUnusedAlternative(hashedCandidate) && usedLocalPaths.Add(hashedCandidate))
        {
            dirMapper?.RegisterReservedFilePath(hashedCandidate);
            log?.Invoke($"[衝突回避] Windowsファイル名・フォルダ名重複のため別名保存します: {remotePath} -> {Path.GetFileName(hashedCandidate)}");
            return hashedCandidate;
        }

        for (int suffix = 2; suffix < 10000; suffix++)
        {
            string next = Path.Combine(dir, BuildBoundedFileNameWithSuffix(leafName, $"_{deterministicHash}_{suffix}"));
            if (IsSafeUnusedAlternative(next) && usedLocalPaths.Add(next))
            {
                dirMapper?.RegisterReservedFilePath(next);
                log?.Invoke($"[衝突回避] Windowsファイル名・フォルダ名重複のため別名保存します: {remotePath} -> {Path.GetFileName(next)}");
                return next;
            }
        }

        throw new IOException($"バッチ内衝突を回避する安全なローカル保存先を確保できませんでした: {remotePath}");
    }

    internal static string BuildSafeLocalPath(string localBaseDir, string remoteFullPath)
        => BuildSafeLocalPath(localBaseDir, remoteFullPath, out _);

    internal static string BuildSafeLocalPath(string localBaseDir, string remoteFullPath, out bool wasTransformed)
    {
        wasTransformed = false;
        string fullBase = NormalizeDirectoryPathPreservingRoot(localBaseDir);
        string baseWithSep = EnsureTrailingDirectorySeparator(fullBase);

        var invalidChars = PlatformServices.PathService.GetPortableInvalidFileNameChars();
        var rawSegments = remoteFullPath
            .Replace("\r", "")
            .Replace("\n", "")
            .Replace("\0", "")
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(s => s is not ("." or ".."))
            .ToArray();

        var safeSegments = new List<string>(rawSegments.Length);
        for (int i = 0; i < rawSegments.Length; i++)
        {
            string rawSeg = rawSegments[i];
            bool isFileSegment = i == rawSegments.Length - 1;
            string safeSeg = SanitizeWindowsSegmentWithHash(rawSeg, invalidChars, isFileSegment);
            if (!string.Equals(safeSeg, rawSeg, StringComparison.Ordinal))
            {
                wasTransformed = true;
            }
            if (safeSeg.Length > 0) safeSegments.Add(safeSeg);
        }

        string candidate = safeSegments.Count == 0
            ? Path.Combine(fullBase, "unnamed_file")
            : Path.Combine(new[] { fullBase }.Concat(safeSegments).ToArray());

        string fullCandidate = Path.GetFullPath(candidate);
        if (!fullCandidate.StartsWith(baseWithSep, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"安全でない保存先パスをブロックしました: {remoteFullPath}");
        }
        return fullCandidate;
    }

    /// <summary>
    /// P2-09: 元ファイル名長に依存しない固定長(49文字以下)のローカル一時ファイルパスを生成する。
    /// </summary>
    internal static string BuildIndependentLocalTempPath(string targetPath, string suffix = ".ftpdxtmp")
    {
        string dir = Path.GetDirectoryName(targetPath) ?? ".";
        return Path.Combine(dir, $"._ftpdx_{Guid.NewGuid():N}{suffix}");
    }

    /// <summary>
    /// P2-09: 元ファイル名長に依存しない固定長(49文字以下)のリモート一時／退避パスを生成する。
    /// </summary>
    internal static string BuildIndependentRemoteTempPath(string remoteDirPrefix, string suffix)
        => $"{remoteDirPrefix}/._ftpdx_{Guid.NewGuid():N}{suffix}";

    /// <summary>
    /// P2-09: ハッシュ・連番・再バックアップ日時などの接尾辞を付与した最終ファイル名が
    /// ファイルシステム上限(255文字)を超えないよう安全に切り詰めて生成する。
    /// </summary>
    /// <summary>
    /// P2-02 (v1.2.12): サロゲートペアを分断せずに、UTF-16 文字数上限 (Windows NTFS: 255) および
    /// UTF-8 バイト長上限 (Linux ext4/xfs/btrfs・macOS APFS: 255) の双方へ収まる最大接頭辞を返す。
    /// </summary>
    private static string TruncateStringToUtf16AndUtf8Limits(string value, int maxChars, int maxUtf8Bytes)
    {
        if (string.IsNullOrEmpty(value) || maxChars <= 0 || maxUtf8Bytes <= 0) return "";
        int charsUsed = 0;
        int bytesUsed = 0;
        int i = 0;
        while (i < value.Length)
        {
            int step = (char.IsHighSurrogate(value[i]) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1])) ? 2 : 1;
            int byteLen = Encoding.UTF8.GetByteCount(value.AsSpan(i, step));
            if (charsUsed + step > maxChars || bytesUsed + byteLen > maxUtf8Bytes)
            {
                break;
            }
            charsUsed += step;
            bytesUsed += byteLen;
            i += step;
        }
        return i >= value.Length ? value : value[..i];
    }

    internal static string BuildBoundedFileNameWithSuffix(
        string baseFileName,
        string suffixTag,
        int maxFileNameChars = 240,
        int maxFileNameUtf8Bytes = 240,
        bool preserveExtension = true)
    {
        string safeBase = string.IsNullOrEmpty(baseFileName) ? "file" : baseFileName;
        string ext = "";
        string stem = safeBase;
        if (preserveExtension)
        {
            string candExt = Path.GetExtension(safeBase);
            if (!string.IsNullOrEmpty(candExt) &&
                candExt.Length <= 32 &&
                Encoding.UTF8.GetByteCount(candExt) <= 64 &&
                safeBase.Length > candExt.Length)
            {
                ext = candExt;
                stem = safeBase[..^ext.Length];
            }
        }

        int suffixChars = suffixTag.Length;
        int suffixBytes = Encoding.UTF8.GetByteCount(suffixTag);
        int extChars = ext.Length;
        int extBytes = Encoding.UTF8.GetByteCount(ext);

        int maxStemChars = Math.Max(1, maxFileNameChars - suffixChars - extChars);
        int maxStemBytes = Math.Max(1, maxFileNameUtf8Bytes - suffixBytes - extBytes);

        if (stem.Length > maxStemChars || Encoding.UTF8.GetByteCount(stem) > maxStemBytes)
        {
            string truncHash = "_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(safeBase))).ToLowerInvariant()[..8];
            if (maxStemChars > truncHash.Length + 1 && maxStemBytes > truncHash.Length + 1)
            {
                string trimmedStem = TruncateStringToUtf16AndUtf8Limits(
                    stem,
                    maxStemChars - truncHash.Length,
                    maxStemBytes - truncHash.Length).TrimEnd(' ', '.');
                if (string.IsNullOrEmpty(trimmedStem)) trimmedStem = "_";
                stem = $"{trimmedStem}{truncHash}";
            }
            else
            {
                stem = TruncateStringToUtf16AndUtf8Limits(stem, maxStemChars, maxStemBytes).TrimEnd(' ', '.');
                if (string.IsNullOrEmpty(stem)) stem = "_";
            }
        }
        return $"{stem}{suffixTag}{ext}";
    }

    internal static string BuildBoundedDirectoryNameWithSuffix(
        string baseDirName,
        string suffixTag,
        int maxDirNameChars = 240,
        int maxDirNameUtf8Bytes = 240)
    {
        string safeBase = string.IsNullOrEmpty(baseDirName) ? "dir" : baseDirName;
        int maxStemChars = Math.Max(1, maxDirNameChars - suffixTag.Length);
        int maxStemBytes = Math.Max(1, maxDirNameUtf8Bytes - Encoding.UTF8.GetByteCount(suffixTag));
        string stem = (safeBase.Length > maxStemChars || Encoding.UTF8.GetByteCount(safeBase) > maxStemBytes)
            ? TruncateStringToUtf16AndUtf8Limits(safeBase, maxStemChars, maxStemBytes).TrimEnd(' ', '.')
            : safeBase;
        if (string.IsNullOrEmpty(stem)) stem = "_";
        return $"{stem}{suffixTag}";
    }

    internal static string BuildBoundedFileNameWithPrefix(
        string baseFileName,
        string prefixTag,
        int maxFileNameChars = 240,
        int maxFileNameUtf8Bytes = 240)
    {
        string safeBase = string.IsNullOrEmpty(baseFileName) ? "file" : baseFileName;
        string ext = Path.GetExtension(safeBase);
        string stem;
        if (!string.IsNullOrEmpty(ext) &&
            ext.Length <= 32 &&
            Encoding.UTF8.GetByteCount(ext) <= 64 &&
            safeBase.Length > ext.Length)
        {
            stem = safeBase[..^ext.Length];
        }
        else
        {
            ext = "";
            stem = safeBase;
        }

        int maxStemChars = Math.Max(1, maxFileNameChars - prefixTag.Length - ext.Length);
        int maxStemBytes = Math.Max(1, maxFileNameUtf8Bytes - Encoding.UTF8.GetByteCount(prefixTag) - Encoding.UTF8.GetByteCount(ext));
        if (stem.Length > maxStemChars || Encoding.UTF8.GetByteCount(stem) > maxStemBytes)
        {
            stem = TruncateStringToUtf16AndUtf8Limits(stem, maxStemChars, maxStemBytes).TrimEnd(' ', '.');
            if (string.IsNullOrEmpty(stem)) stem = "_";
        }
        return $"{prefixTag}{stem}{ext}";
    }

    /// <summary>
    /// P2-01 (v1.2.13): ファイル名・フォルダ名双方で Windows 互換文字置換および
    /// UTF-16 文字数上限 (240) / UTF-8 バイト長上限 (240) を共通の境界関数で一貫保証する。
    /// ・文字変換または長さ制限が発生した場合は元名の決定論的ハッシュ (_{hash}) を付与し、
    ///   長い日本語フォルダ名・ファイル名でも Linux/macOS/Windows の 255 バイト／文字上限を超過せず衝突も防止する。
    /// </summary>
    internal static string SanitizeWindowsSegmentWithHash(string rawSegment, char[] invalidChars, bool preserveExtension)
    {
        string sanitized = SanitizeWindowsSegment(rawSegment, invalidChars);
        bool exceedsLengthLimit = sanitized.Length > 240 || Encoding.UTF8.GetByteCount(sanitized) > 240;
        if (string.Equals(sanitized, rawSegment, StringComparison.Ordinal) && !exceedsLengthLimit)
        {
            return sanitized;
        }

        string hash = ComputeShortDeterministicHash(rawSegment);
        if (preserveExtension)
        {
            return BuildBoundedFileNameWithSuffix(sanitized, $"_{hash}");
        }
        return BuildBoundedDirectoryNameWithSuffix(sanitized, $"_{hash}");
    }

    /// <summary>
    /// P2-13: Path.GetFullPath + 区切り文字境界を考慮した安全な階層包含判定（C:\data と C:\database\x の誤一致を防止）。
    /// </summary>
    public static bool IsPathUnderDirectory(string candidatePath, string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(directoryPath)) return false;
        string fullCandidate = NormalizeDirectoryPathPreservingRoot(candidatePath);
        string fullDir = NormalizeDirectoryPathPreservingRoot(directoryPath);
        if (string.Equals(fullCandidate, fullDir, StringComparison.OrdinalIgnoreCase)) return true;
        string dirWithSep = EnsureTrailingDirectorySeparator(fullDir);
        return fullCandidate.StartsWith(dirWithSep, StringComparison.OrdinalIgnoreCase);
    }

    public static string BuildBackupPreviewFolder(string rootDir, string siteLabel)
    {
        if (string.IsNullOrWhiteSpace(rootDir)) return "";
        string safeSite = SanitizeWindowsSegmentWithHash(
            string.IsNullOrWhiteSpace(siteLabel) ? "site" : siteLabel.Trim(),
            PlatformServices.PathService.GetPortableInvalidFileNameChars(),
            preserveExtension: false);
        return Path.Combine(rootDir.Trim(), safeSite, "YYYYMMDD_HHMMSS_<id>", "files");
    }

    private static string SanitizeWindowsSegment(string segment, char[] invalidChars)
    {
        var chars = segment.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(invalidChars, chars[i]) >= 0) chars[i] = '_';
        }

        string sanitized = new string(chars).TrimEnd(' ', '.');
        if (string.IsNullOrEmpty(sanitized)) sanitized = "_";

        int firstDot = sanitized.IndexOf('.');
        string baseName = firstDot >= 0 ? sanitized[..firstDot] : sanitized;
        if (WindowsReservedNames.Contains(baseName))
        {
            sanitized = "_" + sanitized;
        }

        return sanitized;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    public async Task DisconnectAsync()
    {
        var cts = _keepAliveCts;
        var task = _keepAliveTask;
        _keepAliveCts = null;
        _keepAliveTask = null;

        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            if (task != null)
            {
                try { await Task.WhenAny(task, Task.Delay(500)); } catch { }
            }
            try { cts.Dispose(); } catch { }
        }

        if (Volatile.Read(ref _disposed) != 0) return;

        await _browseLock.WaitAsync();
        try
        {
            if (_browseClient != null)
            {
                try { await _browseClient.DisposeAsync(); } catch { }
                _browseClient = null;
            }
            _connInfo = null;
            _negotiatedProfile = null;
            _establishedEncryptionMode = null;
            _activeSessionId = "";
            _activeServerContext = null;
            LastListingHiddenFilesMayBeIncomplete = false;
            LastConnectDeferredAutoRecoveryDueToReadOnly = false;
            LastConnectRecoveryCheckState = new PendingRecoveryBadgeState(PendingRecoveryCheckStatus.Unknown, 0);
            ConnectionStateChanged?.Invoke("Disconnected");
        }
        finally
        {
            _browseLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        var cts = _keepAliveCts;
        var task = _keepAliveTask;
        _keepAliveCts = null;
        _keepAliveTask = null;

        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            if (task != null)
            {
                try { await Task.WhenAny(task, Task.Delay(500)); } catch { }
            }
            try { cts.Dispose(); } catch { }
        }

        try
        {
            if (await _browseLock.WaitAsync(800))
            {
                try
                {
                    if (_browseClient != null)
                    {
                        try { await _browseClient.DisposeAsync(); } catch { }
                        _browseClient = null;
                    }
                    _connInfo = null;
                    _negotiatedProfile = null;
                }
                finally
                {
                    _browseLock.Release();
                }
            }
        }
        catch { }

        _browseLock.Dispose();
    }
}