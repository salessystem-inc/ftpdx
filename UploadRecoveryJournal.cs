using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace FTPDX;

public enum SafeUploadOutcome
{
    Completed,
    RetryableFailure,
    RecoveryRequired,
    CommitStateUnknown
}

public enum RollbackOutcome
{
    Restored,
    Failed,
    Unknown
}

public sealed class NonRetryableTransferException : IOException
{
    public SafeUploadOutcome Outcome { get; }
    public NonRetryableTransferException(SafeUploadOutcome outcome, string message, Exception? inner = null)
        : base(message, inner)
    {
        Outcome = outcome;
    }
}

internal sealed class UploadSkippedByUserException : Exception
{
    public bool SkipAll { get; }
    public UploadSkippedByUserException(bool skipAll) => SkipAll = skipAll;
}

internal enum OldStageConfirmation
{
    ConfirmedStaged,
    ConfirmedNotStaged,
    Unknown
}

public enum OwnerLivenessState
{
    Live,
    Dead,
    Unknown
}

/// <summary>
/// P1-02: v0.7.4 の固定数値 (0..6) を絶対に維持し、新規状態は 7 以降へ追加。
/// JSON 保存時は文字列形式（JsonStringEnumConverter）で永続化し、将来の互換性破壊を構造的に防止する。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum UploadJournalState
{
    TempPendingCleanup = 0,
    TempUploaded = 1,
    OldStagedPending = 2,
    OldStagedConfirmed = 3,
    Swapped = 4,
    RollbackPending = 5,
    Completed = 6,

    // v0.7.5+ additions (never shift 0..6!)
    TempUploadPending = 7,
    DirectSwapPending = 8,
    OldCleanupPending = 9,
    CommitStateUnknown = 10,
    ManualReviewRequired = 11,
    PathOperationLock = 12
}

public sealed class UploadJournalEntry
{
    public string Id { get; set; } = "";
    public string ResourceKey { get; set; } = "";
    public string SiteKey { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; }
    public string User { get; set; } = "";
    public string RemotePath { get; set; } = "";
    public string SecondaryRemotePath { get; set; } = "";
    public bool RemotePathIsDirectory { get; set; }
    public string TempRemotePath { get; set; } = "";
    public string OldRemotePath { get; set; } = "";
    public long OriginalSize { get; set; } = -1;
    public long ExpectedNewSize { get; set; } = -1;
    public UploadJournalState State { get; set; }
    public string OwnerInstanceId { get; set; } = "";
    public int OwnerProcessId { get; set; }
    public long OwnerProcessStartUtcTicks { get; set; }
    public string OwnerSessionId { get; set; } = "";
    public string UpdatedAtUtc { get; set; } = "";
    public string Note { get; set; } = "";
}

public sealed class UploadJournalDocument
{
    public const int CurrentSchemaVersion = 2;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public long Generation { get; set; }
    public string UpdatedAtUtc { get; set; } = "";
    public string EntriesSha256 { get; set; } = "";
    public List<UploadJournalEntry> Entries { get; set; } = new();
}

/// <summary>
/// P0-01 / P1-02 / P1-05 / P1-06 / P1-07 / P2-12 / P2-14:
/// 独立クラス化された永続復旧ジャーナル。
/// ・schemaVersion + 世代番号(Generation) + SHA-256 完全性検証により、古い .bak の無条件復元による情報消失を防止
/// ・v0.7.4 旧配列形式の自動移行と、v0.7.5 曖昧数値状態の ManualReviewRequired 保護
/// ・プロセス間 Mutex + 3状態プロセス生存確認(Live/Dead/Unknown) + 原子的所有権取得(TryClaimForRecoveryStrict)
/// ・ResourceKey（接続方式非依存）によるリモートリソース保護＋親ディレクトリ／退避／一時ファイルの包含チェック
/// </summary>
internal static class UploadRecoveryJournal
{
    private const string CrossProcessMutexName = @"Local\FTPDX.RecoveryJournal.Lock";
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };
    private static readonly ConcurrentDictionary<string, byte> ActiveInProcessIds = new(StringComparer.Ordinal);

    public static readonly string CurrentInstanceId = Guid.NewGuid().ToString("N");
    public static readonly int CurrentProcessId = Environment.ProcessId;
    public static readonly long CurrentProcessStartUtcTicks = ResolveCurrentProcessStartTicks();

    // 自動テスト用に保存先フォルダを差し替え可能（本番では null = %AppData%\FTPDX）
    internal static string? JournalDirectoryOverride { get; set; }

    private static string EffectiveDirectory => string.IsNullOrWhiteSpace(JournalDirectoryOverride)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FTPDX")
        : JournalDirectoryOverride!;

    public static string JournalPath => Path.Combine(EffectiveDirectory, "recovery_journal.json");
    public static string BackupJournalPath => JournalPath + ".bak";
    public static string GenerationSidecarPath => Path.Combine(EffectiveDirectory, "recovery_journal.gen");

    private static long ResolveCurrentProcessStartTicks()
    {
        try
        {
            using var p = Process.GetCurrentProcess();
            return p.StartTime.ToUniversalTime().Ticks;
        }
        catch
        {
            return DateTime.UtcNow.Ticks;
        }
    }

    private static void TryDeleteLocalTempFile(string path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch { }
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
                $"復旧ジャーナルの状態確認ができません（権限不足またはIOエラー）: {path} ({ex.Message})",
                ex);
        }
    }

    public static void MarkActiveInProcess(string entryId) => ActiveInProcessIds[entryId] = 1;
    public static void UnmarkActiveInProcess(string entryId) => ActiveInProcessIds.TryRemove(entryId, out _);

    /// <summary>
    /// P1-06: 所有プロセスの生存状態を Live / Dead / Unknown の3状態で厳密判定する。
    /// 例外等で確認できない場合は Dead 扱いせず Unknown を返し、他プロセスへの誤干渉を防ぐ。
    /// </summary>
    public static OwnerLivenessState GetOwnerLiveness(UploadJournalEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.OwnerInstanceId) && entry.OwnerProcessId <= 0)
        {
            return OwnerLivenessState.Dead;
        }

        if (string.Equals(entry.OwnerInstanceId, CurrentInstanceId, StringComparison.Ordinal))
        {
            return ActiveInProcessIds.ContainsKey(entry.Id)
                ? OwnerLivenessState.Live
                : OwnerLivenessState.Dead;
        }

        if (entry.OwnerProcessId <= 0)
        {
            return OwnerLivenessState.Unknown;
        }

        try
        {
            using var proc = Process.GetProcessById(entry.OwnerProcessId);
            if (proc.HasExited) return OwnerLivenessState.Dead;
            if (entry.OwnerProcessStartUtcTicks > 0)
            {
                long actualStart = proc.StartTime.ToUniversalTime().Ticks;
                if (Math.Abs(actualStart - entry.OwnerProcessStartUtcTicks) > TimeSpan.FromSeconds(3).Ticks)
                {
                    return OwnerLivenessState.Dead; // PID reused by another process
                }
            }
            return OwnerLivenessState.Live;
        }
        catch (ArgumentException)
        {
            // Process with this PID is definitively not running
            return OwnerLivenessState.Dead;
        }
        catch
        {
            // Access denied or transient OS error -> never assume dead!
            return OwnerLivenessState.Unknown;
        }
    }

    public static bool IsEntryActivelyOwnedByLiveOrUnknownProcess(UploadJournalEntry entry)
    {
        return GetOwnerLiveness(entry) != OwnerLivenessState.Dead;
    }

    /// <summary>
    /// P2-14: 旧レコードで ResourceKey が未設定の場合でも host|port|user を安全に導出する。
    /// </summary>
    public static string ResolveEntryResourceKey(UploadJournalEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.ResourceKey)) return entry.ResourceKey;
        if (!string.IsNullOrWhiteSpace(entry.Host))
        {
            return FtpTransferEngine.BuildResourceKey(entry.Host, entry.Port, entry.User);
        }
        if (!string.IsNullOrWhiteSpace(entry.SiteKey))
        {
            string[] parts = entry.SiteKey.Split('|');
            if (parts.Length >= 3)
            {
                return $"{parts[0]}|{parts[1]}|{parts[2]}";
            }
        }
        return entry.SiteKey;
    }

    /// <summary>
    /// P1-07: リモートパス同士の完全一致・親子階層包含（親フォルダ削除／改名による配下保護突破を防止）を判定する。
    /// </summary>
    public static bool RemotePathsConflict(string opPath, bool opIsDir, string protectedPath)
    {
        if (string.IsNullOrWhiteSpace(opPath) || string.IsNullOrWhiteSpace(protectedPath)) return false;
        string a = FtpTransferEngine.ValidateExactRemotePath(opPath);
        string b = FtpTransferEngine.ValidateExactRemotePath(protectedPath);

        if (string.Equals(a, b, StringComparison.Ordinal)) return true;

        // opPath が protectedPath の親ディレクトリである場合（例: /app の削除・改名は /app/config.php を巻き込む）
        if (opIsDir)
        {
            if (a == "/") return true;
            if (b.StartsWith(a + "/", StringComparison.Ordinal)) return true;
        }

        // protectedPath が opPath の親ディレクトリである場合（例: /app が PathOperationLock 中に /app/config.php を操作）
        if (b == "/" || a.StartsWith(b + "/", StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    public static bool EntryBlocksOperation(UploadJournalEntry entry, string opPath, bool opIsDir)
    {
        if (RemotePathsConflict(opPath, opIsDir, entry.RemotePath)) return true;
        if (!string.IsNullOrWhiteSpace(entry.SecondaryRemotePath) &&
            RemotePathsConflict(opPath, opIsDir, entry.SecondaryRemotePath)) return true;
        if (!string.IsNullOrWhiteSpace(entry.TempRemotePath) &&
            RemotePathsConflict(opPath, opIsDir, entry.TempRemotePath)) return true;
        if (!string.IsNullOrWhiteSpace(entry.OldRemotePath) &&
            RemotePathsConflict(opPath, opIsDir, entry.OldRemotePath)) return true;

        // フォルダに対する進行中ロック(PathOperationLock)が、配下ファイルへの操作をブロック
        if (entry.RemotePathIsDirectory && RemotePathsConflict(entry.RemotePath, true, opPath)) return true;
        return false;
    }

    private static T ExecuteWithLock<T>(Func<T> action)
    {
        string mutexName = string.IsNullOrWhiteSpace(JournalDirectoryOverride)
            ? CrossProcessMutexName
            : $"Local\\FTPDX.RecoveryJournal.{ComputeSha256Hex(JournalDirectoryOverride!)[..12]}";

        using var mutex = new Mutex(false, mutexName);
        bool acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(TimeSpan.FromSeconds(10));
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }
            if (!acquired)
            {
                throw new TimeoutException("復旧ジャーナルのプロセス間ロックを10秒以内に取得できませんでした。");
            }
            return action();
        }
        finally
        {
            if (acquired)
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
        }
    }

    public static List<UploadJournalEntry> LoadForResourceStrict(string resourceKey)
    {
        return ExecuteWithLock(() =>
            LoadDocumentStrictUnlocked().Entries
                .Where(e => string.Equals(ResolveEntryResourceKey(e), resourceKey, StringComparison.Ordinal))
                .ToList());
    }

    public static UploadJournalEntry? FindBlockingEntryForResourcePath(
        string resourceKey,
        string remotePath,
        bool isDirectory = false,
        string? excludeEntryId = null)
    {
        return ExecuteWithLock(() =>
            LoadDocumentStrictUnlocked().Entries.FirstOrDefault(e =>
                string.Equals(ResolveEntryResourceKey(e), resourceKey, StringComparison.Ordinal) &&
                !string.Equals(e.Id, excludeEntryId, StringComparison.Ordinal) &&
                EntryBlocksOperation(e, remotePath, isDirectory)));
    }

    /// <summary>
    /// P1-06: 複数プロセスによる同時復旧を完全に防ぐため、Mutex 内で再読込・所有者生存確認・所有権書換を原子的に行う。
    /// </summary>
    public static bool TryClaimForRecoveryStrict(string entryId, string sessionId, out UploadJournalEntry? claimed)
    {
        UploadJournalEntry? result = null;
        bool ok = ExecuteWithLock(() =>
        {
            var doc = LoadDocumentStrictUnlocked();
            int idx = doc.Entries.FindIndex(x => string.Equals(x.Id, entryId, StringComparison.Ordinal));
            if (idx < 0) return false;

            var entry = doc.Entries[idx];
            if (entry.State == UploadJournalState.ManualReviewRequired) return false;
            if (GetOwnerLiveness(entry) != OwnerLivenessState.Dead) return false;

            entry.OwnerInstanceId = CurrentInstanceId;
            entry.OwnerProcessId = CurrentProcessId;
            entry.OwnerProcessStartUtcTicks = CurrentProcessStartUtcTicks;
            entry.OwnerSessionId = sessionId;
            entry.UpdatedAtUtc = DateTime.UtcNow.ToString("O");
            doc.Entries[idx] = entry;
            SaveDocumentStrictUnlocked(doc);
            MarkActiveInProcess(entry.Id);
            result = entry;
            return true;
        });
        claimed = result;
        return ok;
    }

    /// <summary>
    /// 手動解決ダイアログからの排他所有権取得（ManualReviewRequired も含む Dead エントリを取得可能）。
    /// </summary>
    public static bool TryClaimForManualResolutionStrict(string entryId, string sessionId, out UploadJournalEntry? claimed)
    {
        UploadJournalEntry? result = null;
        bool ok = ExecuteWithLock(() =>
        {
            var doc = LoadDocumentStrictUnlocked();
            int idx = doc.Entries.FindIndex(x => string.Equals(x.Id, entryId, StringComparison.Ordinal));
            if (idx < 0) return false;

            var entry = doc.Entries[idx];
            if (GetOwnerLiveness(entry) != OwnerLivenessState.Dead) return false;

            entry.OwnerInstanceId = CurrentInstanceId;
            entry.OwnerProcessId = CurrentProcessId;
            entry.OwnerProcessStartUtcTicks = CurrentProcessStartUtcTicks;
            entry.OwnerSessionId = sessionId;
            entry.UpdatedAtUtc = DateTime.UtcNow.ToString("O");
            doc.Entries[idx] = entry;
            SaveDocumentStrictUnlocked(doc);
            MarkActiveInProcess(entry.Id);
            result = entry;
            return true;
        });
        claimed = result;
        return ok;
    }

    public static void ReleaseClaimStrict(string entryId)
    {
        try
        {
            ExecuteWithLock(() =>
            {
                var doc = LoadDocumentStrictUnlocked();
                int idx = doc.Entries.FindIndex(x => string.Equals(x.Id, entryId, StringComparison.Ordinal));
                if (idx >= 0)
                {
                    var entry = doc.Entries[idx];
                    if (string.Equals(entry.OwnerInstanceId, CurrentInstanceId, StringComparison.Ordinal))
                    {
                        entry.OwnerInstanceId = "";
                        entry.OwnerProcessId = 0;
                        entry.OwnerProcessStartUtcTicks = 0;
                        entry.UpdatedAtUtc = DateTime.UtcNow.ToString("O");
                        doc.Entries[idx] = entry;
                        SaveDocumentStrictUnlocked(doc);
                    }
                }
                UnmarkActiveInProcess(entryId);
                return true;
            });
        }
        finally
        {
            UnmarkActiveInProcess(entryId);
        }
    }

    /// <summary>
    /// 同一リソース・同一パス／親子階層への排他検証とエントリ登録を単一 Mutex トランザクション内で原子的に実行する。
    /// </summary>
    public static void RegisterNewStrict(UploadJournalEntry entry)
    {
        ExecuteWithLock(() =>
        {
            var doc = LoadDocumentStrictUnlocked();
            string resKey = ResolveEntryResourceKey(entry);
            entry.ResourceKey = resKey;

            var conflict = doc.Entries.FirstOrDefault(e =>
                string.Equals(ResolveEntryResourceKey(e), resKey, StringComparison.Ordinal) &&
                (EntryBlocksOperation(e, entry.RemotePath, entry.RemotePathIsDirectory) ||
                 (!string.IsNullOrWhiteSpace(entry.SecondaryRemotePath) && EntryBlocksOperation(e, entry.SecondaryRemotePath, entry.RemotePathIsDirectory))));

            if (conflict != null)
            {
                var liveness = GetOwnerLiveness(conflict);
                string detail = liveness == OwnerLivenessState.Live
                    ? $"別プロセス(PID:{conflict.OwnerProcessId})が同一または配下パスを操作中です"
                    : (liveness == OwnerLivenessState.Unknown
                        ? $"所有プロセス状態が不明なロック({conflict.State})が存在するため保護停止しました"
                        : $"未解決の復旧保留({conflict.State})が存在するため保護停止しました（「コマンド → 復旧保留の確認・解決...」から解決できます）");
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"{detail}: {conflict.RemotePath}");
            }

            entry.OwnerInstanceId = CurrentInstanceId;
            entry.OwnerProcessId = CurrentProcessId;
            entry.OwnerProcessStartUtcTicks = CurrentProcessStartUtcTicks;
            entry.UpdatedAtUtc = DateTime.UtcNow.ToString("O");
            doc.Entries.Add(entry);
            SaveDocumentStrictUnlocked(doc);
            MarkActiveInProcess(entry.Id);
            return true;
        });
    }

    public static void UpsertStrict(UploadJournalEntry entry)
    {
        ExecuteWithLock(() =>
        {
            var doc = LoadDocumentStrictUnlocked();
            entry.ResourceKey = ResolveEntryResourceKey(entry);
            entry.UpdatedAtUtc = DateTime.UtcNow.ToString("O");
            int idx = doc.Entries.FindIndex(x => string.Equals(x.Id, entry.Id, StringComparison.Ordinal));
            if (idx >= 0) doc.Entries[idx] = entry;
            else doc.Entries.Add(entry);
            SaveDocumentStrictUnlocked(doc);
            return true;
        });
    }

    public static void RemoveStrict(string entryId)
    {
        ExecuteWithLock(() =>
        {
            var doc = LoadDocumentStrictUnlocked();
            int removed = doc.Entries.RemoveAll(x => string.Equals(x.Id, entryId, StringComparison.Ordinal));
            if (removed > 0) SaveDocumentStrictUnlocked(doc);
            UnmarkActiveInProcess(entryId);
            return true;
        });
    }

    private static string ComputeEntriesSha256(List<UploadJournalEntry> entries)
    {
        string canonical = JsonSerializer.Serialize(entries, JsonOpts);
        return ComputeSha256Hex(canonical);
    }

    private static string ComputeSha256Hex(string text)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static long? TryReadGenerationSidecar()
    {
        try
        {
            if (!PathExistsOrThrowIfInaccessible(GenerationSidecarPath)) return null;
            string s = File.ReadAllText(GenerationSidecarPath, Encoding.UTF8).Trim();
            return long.TryParse(s, out long g) ? g : null;
        }
        catch (NonRetryableTransferException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryParseJournalFile(string path, out UploadJournalDocument doc, out bool migratedFromLegacy)
    {
        doc = new UploadJournalDocument();
        migratedFromLegacy = false;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string json = sr.ReadToEnd();
            if (string.IsNullOrWhiteSpace(json)) return false;

            using var jdoc = JsonDocument.Parse(json);
            var root = jdoc.RootElement;

            // SchemaVersion 2 形式 (Object envelope with Generation & EntriesSha256)
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("SchemaVersion", out var verProp))
            {
                int schemaVer = verProp.GetInt32();
                if (schemaVer != UploadJournalDocument.CurrentSchemaVersion)
                {
                    return false;
                }
                var parsed = JsonSerializer.Deserialize<UploadJournalDocument>(json, JsonOpts);
                if (parsed == null || parsed.Entries == null) return false;

                string expectedHash = ComputeEntriesSha256(parsed.Entries);
                if (!string.IsNullOrEmpty(parsed.EntriesSha256) &&
                    !string.Equals(parsed.EntriesSha256, expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    return false; // Integrity check failed
                }

                foreach (var e in parsed.Entries)
                {
                    e.ResourceKey = ResolveEntryResourceKey(e);
                }
                doc = parsed;
                return true;
            }

            // P1-02: レガシー配列形式（v0.7.4 または v0.7.5）の安全な識別・移行
            if (root.ValueKind == JsonValueKind.Array)
            {
                var migrated = new List<UploadJournalEntry>();
                foreach (var elem in root.EnumerateArray())
                {
                    if (elem.ValueKind != JsonValueKind.Object) return false;

                    bool hasOwnerFields =
                        (elem.TryGetProperty("OwnerProcessId", out var opid) && opid.ValueKind == JsonValueKind.Number && opid.GetInt32() > 0) ||
                        (elem.TryGetProperty("OwnerInstanceId", out var oiid) && oiid.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(oiid.GetString()));
                    bool stateIsNumeric = elem.TryGetProperty("State", out var stProp) && stProp.ValueKind == JsonValueKind.Number;

                    var entry = JsonSerializer.Deserialize<UploadJournalEntry>(elem.GetRawText(), JsonOpts);
                    if (entry == null) return false;
                    entry.ResourceKey = ResolveEntryResourceKey(entry);

                    // v0.7.5 の数値状態は v0.7.4 とシフトして衝突し得るため、自動削除や誤復元をせず ManualReviewRequired として厳格保護する
                    if (hasOwnerFields && stateIsNumeric)
                    {
                        entry.State = UploadJournalState.ManualReviewRequired;
                        entry.Note = $"[v0.7.5 移行保護] 旧数値状態({stProp.GetInt32()})の自動解釈を避けるため手動確認待ちへ保護しました。";
                    }
                    // v0.7.4 は OwnerProcessId が存在せず、0..6 がそのまま現 enum 数値と1対1一致するため安全に移行可能
                    migrated.Add(entry);
                }

                doc = new UploadJournalDocument
                {
                    SchemaVersion = UploadJournalDocument.CurrentSchemaVersion,
                    Generation = 1,
                    UpdatedAtUtc = DateTime.UtcNow.ToString("O"),
                    EntriesSha256 = ComputeEntriesSha256(migrated),
                    Entries = migrated
                };
                migratedFromLegacy = true;
                return true;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// P1-05: 破損またはアクセス不能なメインジャーナルに対して古い .bak を無条件採用しない。
    /// 最新世代を保証できる場合のみ読み込み、破損・世代不整合時は証拠保全して例外停止する。
    /// </summary>
    private static UploadJournalDocument LoadDocumentStrictUnlocked()
    {
        bool primaryExists = PathExistsOrThrowIfInaccessible(JournalPath);
        bool bakExists = PathExistsOrThrowIfInaccessible(BackupJournalPath);
        long? expectedMinGen = TryReadGenerationSidecar();

        if (!primaryExists)
        {
            if (bakExists || expectedMinGen.HasValue)
            {
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"メインの復旧ジャーナル({JournalPath})が欠落していますが、過去世代の痕跡が検出されました。古い世代での誤上書きを防ぐため操作を中止しました。");
            }
            return new UploadJournalDocument { Generation = 0 };
        }

        if (TryParseJournalFile(JournalPath, out var primaryDoc, out bool migrated))
        {
            if (!migrated && expectedMinGen.HasValue && primaryDoc.Generation < expectedMinGen.Value)
            {
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"復旧ジャーナルの世代番号({primaryDoc.Generation})が最新記録({expectedMinGen.Value})より古いため、不整合を検知して安全停止しました。");
            }

            if (migrated)
            {
                SaveDocumentStrictUnlocked(primaryDoc);
            }
            return primaryDoc;
        }

        // メインジャーナル破損時: .corrupt へ証拠保全し、古い .bak は無条件復元せず安全停止する
        string corruptBackup = $"{JournalPath}.corrupt.{DateTime.Now:yyyyMMddHHmmss}";
        try { File.Copy(JournalPath, corruptBackup, overwrite: true); } catch { }

        throw new NonRetryableTransferException(
            SafeUploadOutcome.RecoveryRequired,
            $"復旧ジャーナル({JournalPath})が破損または改ざん検知されたため、古い世代への誤復元を防ぐ目的で安全停止しました。\n退避先: {corruptBackup}");
    }

    private static void SaveDocumentStrictUnlocked(UploadJournalDocument doc)
    {
        string dir = EffectiveDirectory;
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        // 正常に解析可能な現行ファイルのみ .bak へ世代退避
        if (PathExistsOrThrowIfInaccessible(JournalPath) && TryParseJournalFile(JournalPath, out _, out _))
        {
            File.Copy(JournalPath, BackupJournalPath, overwrite: true);
        }

        doc.SchemaVersion = UploadJournalDocument.CurrentSchemaVersion;
        doc.Generation = Math.Max(doc.Generation, TryReadGenerationSidecar() ?? 0) + 1;
        doc.UpdatedAtUtc = DateTime.UtcNow.ToString("O");
        doc.EntriesSha256 = ComputeEntriesSha256(doc.Entries);

        string tmp = $"{JournalPath}.{Guid.NewGuid():N}.ftpdxtmp";
        string tmpGen = $"{GenerationSidecarPath}.{Guid.NewGuid():N}.ftpdxtmp";
        try
        {
            string json = JsonSerializer.Serialize(doc, JsonOpts);
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, JournalPath, overwrite: true);

            File.WriteAllText(tmpGen, doc.Generation.ToString(), new UTF8Encoding(false));
            File.Move(tmpGen, GenerationSidecarPath, overwrite: true);
        }
        catch (Exception ex)
        {
            TryDeleteLocalTempFile(tmp);
            TryDeleteLocalTempFile(tmpGen);
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"復旧ジャーナルの永続保存に失敗しました（データ保護のため操作を中止します）: {ex.Message}",
                ex);
        }
    }
}
