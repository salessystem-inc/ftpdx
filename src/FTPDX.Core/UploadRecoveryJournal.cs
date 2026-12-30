using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Buffers;
using System.Buffers.Text;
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

/// <summary>
/// v2.7.20: 復旧ジャーナルの読み込み・検証・移行における構造化障害分類。
/// 旧形式・未対応将来スキーマ・JSON構文不正・整合性不一致・世代不一致・WAL不整合・I/O権限障害を厳密区別する。
/// </summary>
public enum JournalLoadFailureKind
{
    None = 0,
    UnsupportedFutureSchema = 1,
    JsonSyntaxError = 2,
    IntegrityHashMismatch = 3,
    InvalidSchemaStructureOrEnum = 4,
    GenerationMismatch = 5,
    MissingPrimaryWithHistoryTrace = 6,
    WalParseError = 7,
    WalIntegrityMismatch = 8,
    IoOrPermissionError = 9
}

/// <summary>
/// v2.7.20: 転送バッチ開始前の共通復旧ジャーナル事前検証・自動移行結果。
/// </summary>
public sealed record JournalPreflightResult(
    bool IsHealthy,
    bool WasMigrated,
    int EntryCount,
    int SchemaVersion,
    long Generation,
    JournalLoadFailureKind FailureKind = JournalLoadFailureKind.None,
    string DiagnosticMessage = "",
    string? BackupCopyPath = null,
    bool BackupCopySucceeded = false);

public sealed class NonRetryableTransferException : IOException
{
    public SafeUploadOutcome Outcome { get; }
    public bool IsTransientDeferredRecoverable { get; }
    public DateTime? DeferReverifyUntilUtc { get; }
    public bool RequiresClientReset { get; }
    public Task? AbandonedPendingOperation { get; }
    public JournalLoadFailureKind JournalFailureKind { get; }
    public string? DiagnosticBackupPath { get; }
    public bool DiagnosticBackupSucceeded { get; }

    public NonRetryableTransferException(
        SafeUploadOutcome outcome,
        string message,
        Exception? inner = null,
        bool isTransientDeferredRecoverable = false,
        DateTime? deferReverifyUntilUtc = null,
        bool requiresClientReset = false,
        Task? abandonedPendingOperation = null,
        JournalLoadFailureKind journalFailureKind = JournalLoadFailureKind.None,
        string? diagnosticBackupPath = null,
        bool diagnosticBackupSucceeded = false)
        : base(message, inner)
    {
        Outcome = outcome;
        IsTransientDeferredRecoverable = isTransientDeferredRecoverable;
        DeferReverifyUntilUtc = deferReverifyUntilUtc;
        RequiresClientReset = requiresClientReset;
        AbandonedPendingOperation = abandonedPendingOperation;
        JournalFailureKind = journalFailureKind;
        DiagnosticBackupPath = diagnosticBackupPath;
        DiagnosticBackupSucceeded = diagnosticBackupSucceeded;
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
/// v0.7.4 の固定数値 (0..6) を絶対に維持し、新規状態は 7 以降へ追加。
/// JSON 保存時は文字列形式（JsonStringEnumConverter）で永続化する。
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
    PathOperationLock = 12,
    ManualRestoreStaging = 13
}

/// <summary>
/// P1-01: v0.7.6 SchemaVersion=2 専用の固定 DTO（当時の正確なプロパティ定義・順序で SHA-256 を検証するため）。
/// </summary>
internal sealed class UploadJournalEntryV2_076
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

/// <summary>
/// P1-01: v0.7.7 SchemaVersion=2 専用の固定 DTO（StagedCurrentMainRemotePath 追加版の SHA-256 検証用）。
/// </summary>
internal sealed class UploadJournalEntryV2_077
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
    public string StagedCurrentMainRemotePath { get; set; } = "";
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

/// <summary>
/// P1-01 (v1.2.7): v0.7.8〜v1.2.6 SchemaVersion=3 専用の固定 DTO（当時の正確なプロパティ定義・順序で SHA-256 を検証して SchemaVersion=4 へ無損失移行するため）。
/// </summary>
internal sealed class UploadJournalEntryV3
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
    public string StagedCurrentMainRemotePath { get; set; } = "";
    public List<string> StagedCurrentMainHistory { get; set; } = new();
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

/// <summary>
/// P1-01 / P2-01 (v1.2.8): 復旧ジャーナル上の PC 側バックアップ要否を表す 3 状態。
/// ・Unknown: 旧形式 (SchemaVersion &lt;= 3 等) からの移行など要否を断定できない状態（旧版の保全を最優先し自動削除しない）。
/// ・NotRequired: バックアップ機能無効、または上書きすべき既存ファイルが存在しない新規アップロード。
/// ・Required: PC 側バックアップ有効かつ上書き対象ファイルが存在するアップロード（SHA-256 健全性を確認できるまで旧版削除禁止）。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum LocalBackupRequirement
{
    Unknown = 0,
    NotRequired = 1,
    Required = 2
}

/// <summary>
/// P1-01 (v1.2.8): v1.2.7 SchemaVersion=4 専用の固定 DTO（当時の正確なプロパティ定義・順序で SHA-256 を検証して SchemaVersion=5 へ無損失移行するため）。
/// </summary>
internal sealed class UploadJournalEntryV4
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
    public string StagedCurrentMainRemotePath { get; set; } = "";
    public List<string> StagedCurrentMainHistory { get; set; } = new();
    public long OriginalSize { get; set; } = -1;
    public long ExpectedNewSize { get; set; } = -1;
    public UploadJournalState State { get; set; }
    public string OwnerInstanceId { get; set; } = "";
    public int OwnerProcessId { get; set; }
    public long OwnerProcessStartUtcTicks { get; set; }
    public string OwnerSessionId { get; set; } = "";
    public string UpdatedAtUtc { get; set; } = "";
    public string Note { get; set; } = "";
    public bool LocalBackupRequired { get; set; }
    public string LocalBackupPath { get; set; } = "";
    public string LocalBackupSha256 { get; set; } = "";
    public long LocalBackupSize { get; set; } = -1;
}

/// <summary>
/// P1-01 (v1.2.10): v1.2.8〜v1.2.9 SchemaVersion=5 専用の固定 DTO（当時の正確なプロパティ定義・順序で SHA-256 を検証して SchemaVersion=6 へ無損失移行するため）。
/// </summary>
internal sealed class UploadJournalEntryV5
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
    public string StagedCurrentMainRemotePath { get; set; } = "";
    public List<string> StagedCurrentMainHistory { get; set; } = new();
    public long OriginalSize { get; set; } = -1;
    public long ExpectedNewSize { get; set; } = -1;
    public UploadJournalState State { get; set; }
    public string OwnerInstanceId { get; set; } = "";
    public int OwnerProcessId { get; set; }
    public long OwnerProcessStartUtcTicks { get; set; }
    public string OwnerSessionId { get; set; } = "";
    public string UpdatedAtUtc { get; set; } = "";
    public string Note { get; set; } = "";
    public LocalBackupRequirement LocalBackupRequirement { get; set; } = LocalBackupRequirement.NotRequired;
    public string LocalBackupPath { get; set; } = "";
    public string LocalBackupSha256 { get; set; } = "";
    public long LocalBackupSize { get; set; } = -1;
}

/// <summary>
/// v2.3.0: v1.2.10〜v2.2.0 SchemaVersion=6 専用の固定 DTO（当時の正確なプロパティ定義・順序で SHA-256 を検証して SchemaVersion=7 へ無損失移行するため）。
/// </summary>
internal sealed class UploadJournalEntryV6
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
    public string StagedCurrentMainRemotePath { get; set; } = "";
    public List<string> StagedCurrentMainHistory { get; set; } = new();
    public long OriginalSize { get; set; } = -1;
    public long ExpectedNewSize { get; set; } = -1;
    public UploadJournalState State { get; set; }
    public string OwnerInstanceId { get; set; } = "";
    public int OwnerProcessId { get; set; }
    public long OwnerProcessStartUtcTicks { get; set; }
    public string OwnerSessionId { get; set; } = "";
    public string UpdatedAtUtc { get; set; } = "";
    public string Note { get; set; } = "";
    public LocalBackupRequirement LocalBackupRequirement { get; set; } = LocalBackupRequirement.NotRequired;
    public string LocalBackupPath { get; set; } = "";
    public string LocalBackupSha256 { get; set; } = "";
    public long LocalBackupSize { get; set; } = -1;
    public string LocalBackupSnapshotDir { get; set; } = "";
    public string LocalBackupManifestPath { get; set; } = "";
}

/// <summary>
/// v2.3.3 (P2-03): v2.3.0〜v2.3.2 SchemaVersion=7 専用の固定 DTO（当時の正確なプロパティ定義・順序で SHA-256 を検証し、
/// 未反映 WAL を再生してから SchemaVersion=8 へ無損失移行するため）。
/// </summary>
internal sealed class UploadJournalEntryV7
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
    public string StagedCurrentMainRemotePath { get; set; } = "";
    public List<string> StagedCurrentMainHistory { get; set; } = new();
    public long OriginalSize { get; set; } = -1;
    public long ExpectedNewSize { get; set; } = -1;
    public UploadJournalState State { get; set; }
    public string OwnerInstanceId { get; set; } = "";
    public int OwnerProcessId { get; set; }
    public long OwnerProcessStartUtcTicks { get; set; }
    public string OwnerSessionId { get; set; } = "";
    public string UpdatedAtUtc { get; set; } = "";
    public string Note { get; set; } = "";
    public LocalBackupRequirement LocalBackupRequirement { get; set; } = LocalBackupRequirement.NotRequired;
    public string LocalBackupPath { get; set; } = "";
    public string LocalBackupSha256 { get; set; } = "";
    public long LocalBackupSize { get; set; } = -1;
    public string LocalBackupSnapshotDir { get; set; } = "";
    public string LocalBackupManifestPath { get; set; } = "";
    public UnknownCauseKind LastUnknownCause { get; set; } = UnknownCauseKind.None;
    public int ReverifyAttemptCount { get; set; }
    public string NextReverifyAfterUtc { get; set; } = "";
    public AutoRecoveryMode LastRecoveryMode { get; set; } = AutoRecoveryMode.Standard;
    public bool UserCanceled { get; set; }
    public ManualReviewReasonCode ManualReviewReasonCode { get; set; } = ManualReviewReasonCode.None;
}

/// <summary>
/// v2.3.6: v2.3.3〜v2.3.5 SchemaVersion=8 専用の固定 DTO（当時の正確なプロパティ定義・順序で SHA-256 を検証し、
/// 未反映 WAL を再生してから SchemaVersion=9 へ無損失移行するため）。
/// </summary>
internal sealed class UploadJournalEntryV8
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
    public string StagedCurrentMainRemotePath { get; set; } = "";
    public List<string> StagedCurrentMainHistory { get; set; } = new();
    public long OriginalSize { get; set; } = -1;
    public long ExpectedNewSize { get; set; } = -1;
    public UploadJournalState State { get; set; }
    public string OwnerInstanceId { get; set; } = "";
    public int OwnerProcessId { get; set; }
    public long OwnerProcessStartUtcTicks { get; set; }
    public string OwnerSessionId { get; set; } = "";
    public string UpdatedAtUtc { get; set; } = "";
    public string Note { get; set; } = "";
    public LocalBackupRequirement LocalBackupRequirement { get; set; } = LocalBackupRequirement.NotRequired;
    public string LocalBackupPath { get; set; } = "";
    public string LocalBackupSha256 { get; set; } = "";
    public long LocalBackupSize { get; set; } = -1;
    public string LocalBackupSnapshotDir { get; set; } = "";
    public string LocalBackupManifestPath { get; set; } = "";
    public UnknownCauseKind LastUnknownCause { get; set; } = UnknownCauseKind.None;
    public int ReverifyAttemptCount { get; set; }
    public string NextReverifyAfterUtc { get; set; } = "";
    public AutoRecoveryMode LastRecoveryMode { get; set; } = AutoRecoveryMode.Standard;
    public bool UserCanceled { get; set; }
    public ManualReviewReasonCode ManualReviewReasonCode { get; set; } = ManualReviewReasonCode.None;
    public bool PendingStrictApproval { get; set; }
    public string PendingStrictApprovalOperation { get; set; } = "";
}

/// <summary>
/// v2.3.9 (P1-04): v2.3.6〜v2.3.8 SchemaVersion=9 専用の固定 DTO（当時の正確なプロパティ定義・順序で SHA-256 を検証し、
/// 未反映 WAL を再生してから SchemaVersion=10 へ無損失移行するため）。
/// </summary>
internal sealed class UploadJournalEntryV9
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
    public string StagedCurrentMainRemotePath { get; set; } = "";
    public List<string> StagedCurrentMainHistory { get; set; } = new();
    public long OriginalSize { get; set; } = -1;
    public long ExpectedNewSize { get; set; } = -1;
    public UploadJournalState State { get; set; }
    public string OwnerInstanceId { get; set; } = "";
    public int OwnerProcessId { get; set; }
    public long OwnerProcessStartUtcTicks { get; set; }
    public string OwnerSessionId { get; set; } = "";
    public string UpdatedAtUtc { get; set; } = "";
    public string Note { get; set; } = "";
    public LocalBackupRequirement LocalBackupRequirement { get; set; } = LocalBackupRequirement.NotRequired;
    public string LocalBackupPath { get; set; } = "";
    public string LocalBackupSha256 { get; set; } = "";
    public long LocalBackupSize { get; set; } = -1;
    public string LocalBackupSnapshotDir { get; set; } = "";
    public string LocalBackupManifestPath { get; set; } = "";
    public UnknownCauseKind LastUnknownCause { get; set; } = UnknownCauseKind.None;
    public int ReverifyAttemptCount { get; set; }
    public string NextReverifyAfterUtc { get; set; } = "";
    public AutoRecoveryMode LastRecoveryMode { get; set; } = AutoRecoveryMode.Standard;
    public bool UserCanceled { get; set; }
    public ManualReviewReasonCode ManualReviewReasonCode { get; set; } = ManualReviewReasonCode.None;
    public bool PendingStrictApproval { get; set; }
    public string PendingStrictApprovalOperation { get; set; } = "";
    public UploadJournalState? PriorStateBeforeManualReview { get; set; }
    public string LastVerifiedServerSummary { get; set; } = "";
    public string ManualReviewBlockingReason { get; set; } = "";
}

/// <summary>
/// v2.3.10 (P2-02): v2.3.9 SchemaVersion=10 専用の固定 DTO（当時の正確なプロパティ定義・順序で SHA-256 を検証し、
/// 未反映 WAL を再生してから SchemaVersion=11 へ無損失移行するため）。
/// </summary>
internal sealed class UploadJournalEntryV10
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
    public string StagedCurrentMainRemotePath { get; set; } = "";
    public List<string> StagedCurrentMainHistory { get; set; } = new();
    public long OriginalSize { get; set; } = -1;
    public long ExpectedNewSize { get; set; } = -1;
    public UploadJournalState State { get; set; }
    public string OwnerInstanceId { get; set; } = "";
    public int OwnerProcessId { get; set; }
    public long OwnerProcessStartUtcTicks { get; set; }
    public string OwnerSessionId { get; set; } = "";
    public string UpdatedAtUtc { get; set; } = "";
    public string Note { get; set; } = "";
    public LocalBackupRequirement LocalBackupRequirement { get; set; } = LocalBackupRequirement.NotRequired;
    public string LocalBackupPath { get; set; } = "";
    public string LocalBackupSha256 { get; set; } = "";
    public long LocalBackupSize { get; set; } = -1;
    public string LocalBackupSnapshotDir { get; set; } = "";
    public string LocalBackupManifestPath { get; set; } = "";
    public UnknownCauseKind LastUnknownCause { get; set; } = UnknownCauseKind.None;
    public int ReverifyAttemptCount { get; set; }
    public string NextReverifyAfterUtc { get; set; } = "";
    public AutoRecoveryMode LastRecoveryMode { get; set; } = AutoRecoveryMode.Standard;
    public bool UserCanceled { get; set; }
    public ManualReviewReasonCode ManualReviewReasonCode { get; set; } = ManualReviewReasonCode.None;
    public bool PendingStrictApproval { get; set; }
    public string PendingStrictApprovalOperation { get; set; } = "";
    public UploadJournalState? PriorStateBeforeManualReview { get; set; }
    public string LastVerifiedServerSummary { get; set; } = "";
    public string ManualReviewBlockingReason { get; set; } = "";
    public PreservationTransactionPhase PreservationPhase { get; set; } = PreservationTransactionPhase.None;
    public string PreservationDirectory { get; set; } = "";
    public string PreservationManifestPath { get; set; } = "";
    public string PreservationManifestSha256 { get; set; } = "";
    public string LinkedPriorPreservationManifestPath { get; set; } = "";
}

/// <summary>
/// v2.3.11 (P2-02): v2.3.10 SchemaVersion=11 専用の固定 DTO（当時の正確なプロパティ定義・順序で SHA-256 を検証し、
/// 未反映 WAL を再生してから SchemaVersion=12 へ無損失移行するため）。
/// </summary>
internal sealed class UploadJournalEntryV11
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
    public string StagedCurrentMainRemotePath { get; set; } = "";
    public List<string> StagedCurrentMainHistory { get; set; } = new();
    public long OriginalSize { get; set; } = -1;
    public long ExpectedNewSize { get; set; } = -1;
    public UploadJournalState State { get; set; }
    public string OwnerInstanceId { get; set; } = "";
    public int OwnerProcessId { get; set; }
    public long OwnerProcessStartUtcTicks { get; set; }
    public string OwnerSessionId { get; set; } = "";
    public string UpdatedAtUtc { get; set; } = "";
    public string Note { get; set; } = "";
    public LocalBackupRequirement LocalBackupRequirement { get; set; } = LocalBackupRequirement.NotRequired;
    public string LocalBackupPath { get; set; } = "";
    public string LocalBackupSha256 { get; set; } = "";
    public long LocalBackupSize { get; set; } = -1;
    public string LocalBackupSnapshotDir { get; set; } = "";
    public string LocalBackupManifestPath { get; set; } = "";
    public UnknownCauseKind LastUnknownCause { get; set; } = UnknownCauseKind.None;
    public int ReverifyAttemptCount { get; set; }
    public string NextReverifyAfterUtc { get; set; } = "";
    public AutoRecoveryMode LastRecoveryMode { get; set; } = AutoRecoveryMode.Standard;
    public bool UserCanceled { get; set; }
    public ManualReviewReasonCode ManualReviewReasonCode { get; set; } = ManualReviewReasonCode.None;
    public bool PendingStrictApproval { get; set; }
    public string PendingStrictApprovalOperation { get; set; } = "";
    public UploadJournalState? PriorStateBeforeManualReview { get; set; }
    public string LastVerifiedServerSummary { get; set; } = "";
    public string ManualReviewBlockingReason { get; set; } = "";
    public PreservationTransactionPhase PreservationPhase { get; set; } = PreservationTransactionPhase.None;
    public string PreservationDirectory { get; set; } = "";
    public string PreservationManifestPath { get; set; } = "";
    public string PreservationManifestSha256 { get; set; } = "";
    public string LinkedPriorPreservationManifestPath { get; set; } = "";
    public string ExpectedNewSha256 { get; set; } = "";
}

/// <summary>
/// v2.3.12 (P1-02 / P2-02): v2.3.11 SchemaVersion=12 専用の固定 DTO（当時の正確なプロパティ定義・順序で SHA-256 を検証し、
/// 未反映 WAL を再生してから SchemaVersion=13 へ無損失移行するため）。
/// </summary>
internal sealed class UploadJournalEntryV12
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
    public string StagedCurrentMainRemotePath { get; set; } = "";
    public List<string> StagedCurrentMainHistory { get; set; } = new();
    public long OriginalSize { get; set; } = -1;
    public long ExpectedNewSize { get; set; } = -1;
    public UploadJournalState State { get; set; }
    public string OwnerInstanceId { get; set; } = "";
    public int OwnerProcessId { get; set; }
    public long OwnerProcessStartUtcTicks { get; set; }
    public string OwnerSessionId { get; set; } = "";
    public string UpdatedAtUtc { get; set; } = "";
    public string Note { get; set; } = "";
    public LocalBackupRequirement LocalBackupRequirement { get; set; } = LocalBackupRequirement.NotRequired;
    public string LocalBackupPath { get; set; } = "";
    public string LocalBackupSha256 { get; set; } = "";
    public long LocalBackupSize { get; set; } = -1;
    public string LocalBackupSnapshotDir { get; set; } = "";
    public string LocalBackupManifestPath { get; set; } = "";
    public UnknownCauseKind LastUnknownCause { get; set; } = UnknownCauseKind.None;
    public int ReverifyAttemptCount { get; set; }
    public string NextReverifyAfterUtc { get; set; } = "";
    public AutoRecoveryMode LastRecoveryMode { get; set; } = AutoRecoveryMode.Standard;
    public bool UserCanceled { get; set; }
    public ManualReviewReasonCode ManualReviewReasonCode { get; set; } = ManualReviewReasonCode.None;
    public bool PendingStrictApproval { get; set; }
    public string PendingStrictApprovalOperation { get; set; } = "";
    public UploadJournalState? PriorStateBeforeManualReview { get; set; }
    public string LastVerifiedServerSummary { get; set; } = "";
    public string ManualReviewBlockingReason { get; set; } = "";
    public PreservationTransactionPhase PreservationPhase { get; set; } = PreservationTransactionPhase.None;
    public string PreservationDirectory { get; set; } = "";
    public string PreservationManifestPath { get; set; } = "";
    public string PreservationManifestSha256 { get; set; } = "";
    public string LinkedPriorPreservationManifestPath { get; set; } = "";
    public string ExpectedNewSha256 { get; set; } = "";
    public string PriorPreservedEntryId { get; set; } = "";
}

/// <summary>
/// 現行 SchemaVersion=13 (v2.3.12+ Auto-Recovery 2.1) の復旧ジャーナルエントリ。
/// ・SchemaVersion=12 の全フィールドを完全保持した上で、非原子的削除回避によりサーバー上へ保持した
///   補助候補パス一覧 (RetainedServerAuxiliaryPaths) を永続保持し、終了履歴まで確実に引き継ぐ。
/// ・SchemaVersion &lt;= 12 はそれぞれの固定 DTO（および Schema 6〜12 の未反映 WAL ハッシュチェーン検証・再生）で無損失移行する。
/// </summary>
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
    public string StagedCurrentMainRemotePath { get; set; } = "";
    public List<string> StagedCurrentMainHistory { get; set; } = new();
    public long OriginalSize { get; set; } = -1;
    public long ExpectedNewSize { get; set; } = -1;
    public UploadJournalState State { get; set; }
    public string OwnerInstanceId { get; set; } = "";
    public int OwnerProcessId { get; set; }
    public long OwnerProcessStartUtcTicks { get; set; }
    public string OwnerSessionId { get; set; } = "";
    /// <summary>v2.7.8 (P1-01): 転送ジョブ作成時にのみ設定される不変の由来ジョブID（claim所有者更新では変更しない）。</summary>
    public string OriginJobId { get; set; } = "";
    public string UpdatedAtUtc { get; set; } = "";
    public string Note { get; set; } = "";
    public LocalBackupRequirement LocalBackupRequirement { get; set; } = LocalBackupRequirement.NotRequired;
    public string LocalBackupPath { get; set; } = "";
    public string LocalBackupSha256 { get; set; } = "";
    public long LocalBackupSize { get; set; } = -1;
    public string LocalBackupSnapshotDir { get; set; } = "";
    public string LocalBackupManifestPath { get; set; } = "";
    public UnknownCauseKind LastUnknownCause { get; set; } = UnknownCauseKind.None;
    public int ReverifyAttemptCount { get; set; }
    public string NextReverifyAfterUtc { get; set; } = "";
    public AutoRecoveryMode LastRecoveryMode { get; set; } = AutoRecoveryMode.Standard;
    public bool UserCanceled { get; set; }
    public ManualReviewReasonCode ManualReviewReasonCode { get; set; } = ManualReviewReasonCode.None;
    public bool PendingStrictApproval { get; set; }
    public string PendingStrictApprovalOperation { get; set; } = "";
    public UploadJournalState? PriorStateBeforeManualReview { get; set; }
    public string LastVerifiedServerSummary { get; set; } = "";
    public string ManualReviewBlockingReason { get; set; } = "";
    public PreservationTransactionPhase PreservationPhase { get; set; } = PreservationTransactionPhase.None;
    public string PreservationDirectory { get; set; } = "";
    public string PreservationManifestPath { get; set; } = "";
    public string PreservationManifestSha256 { get; set; } = "";
    public string LinkedPriorPreservationManifestPath { get; set; } = "";
    public string ExpectedNewSha256 { get; set; } = "";
    public string PriorPreservedEntryId { get; set; } = "";
    public List<string> RetainedServerAuxiliaryPaths { get; set; } = new();

    [JsonIgnore]
    public bool LocalBackupRequired
    {
        get => LocalBackupRequirement == LocalBackupRequirement.Required;
        set => LocalBackupRequirement = value ? LocalBackupRequirement.Required : LocalBackupRequirement.NotRequired;
    }
}

/// <summary>
/// v1.9.0: アップロード復旧ジャーナルの追記型 WAL レコード（SHA-256 ハッシュチェーン検証付き）。
/// バッチ処理中の高頻度な通常状態遷移（TempUploadPending / TempUploaded / DirectSwapPending / Swapped / Remove）を
/// 1行追記で永続化し、全件 JSON 再生成・ハッシュ再計算・ファイル置換を大幅削減する。
/// </summary>
internal sealed class UploadJournalWalRecord
{
    public long G { get; set; }
    public long Seq { get; set; }
    public string Op { get; set; } = "U"; // "U" = Upsert/Register, "D" = Remove
    public string Id { get; set; } = "";
    public UploadJournalEntry? Entry { get; set; }
    public string PrevH { get; set; } = "";
    public string H { get; set; } = "";
}

/// <summary>
/// v2.3.1 (P1-03): SchemaVersion=6 (v1.9.0〜v2.2.0) の未反映 WAL レコードを正確な旧 DTO (UploadJournalEntryV6) で
/// SHA-256 ハッシュチェーン検証・再生してから SchemaVersion=7 へ無損失移行するための固定 WAL レコード。
/// </summary>
internal sealed class UploadJournalWalRecordV6
{
    public long G { get; set; }
    public long Seq { get; set; }
    public string Op { get; set; } = "U";
    public string Id { get; set; } = "";
    public UploadJournalEntryV6? Entry { get; set; }
    public string PrevH { get; set; } = "";
    public string H { get; set; } = "";
}

/// <summary>
/// v2.3.3 (P2-03): SchemaVersion=7 (v2.3.0〜v2.3.2) の未反映 WAL レコードを正確な旧 DTO (UploadJournalEntryV7) で
/// SHA-256 ハッシュチェーン検証・再生してから SchemaVersion=8 へ無損失移行するための固定 WAL レコード。
/// </summary>
internal sealed class UploadJournalWalRecordV7
{
    public long G { get; set; }
    public long Seq { get; set; }
    public string Op { get; set; } = "U";
    public string Id { get; set; } = "";
    public UploadJournalEntryV7? Entry { get; set; }
    public string PrevH { get; set; } = "";
    public string H { get; set; } = "";
}

/// <summary>
/// v2.3.6: SchemaVersion=8 (v2.3.3〜v2.3.5) の未反映 WAL レコードを正確な旧 DTO (UploadJournalEntryV8) で
/// SHA-256 ハッシュチェーン検証・再生してから SchemaVersion=9 へ無損失移行するための固定 WAL レコード。
/// </summary>
internal sealed class UploadJournalWalRecordV8
{
    public long G { get; set; }
    public long Seq { get; set; }
    public string Op { get; set; } = "U";
    public string Id { get; set; } = "";
    public UploadJournalEntryV8? Entry { get; set; }
    public string PrevH { get; set; } = "";
    public string H { get; set; } = "";
}

/// <summary>
/// v2.3.9 (P1-04): SchemaVersion=9 (v2.3.6〜v2.3.8) の未反映 WAL レコードを正確な旧 DTO (UploadJournalEntryV9) で
/// SHA-256 ハッシュチェーン検証・再生してから SchemaVersion=10 へ無損失移行するための固定 WAL レコード。
/// </summary>
internal sealed class UploadJournalWalRecordV9
{
    public long G { get; set; }
    public long Seq { get; set; }
    public string Op { get; set; } = "U";
    public string Id { get; set; } = "";
    public UploadJournalEntryV9? Entry { get; set; }
    public string PrevH { get; set; } = "";
    public string H { get; set; } = "";
}

/// <summary>
/// v2.3.10 (P2-02): SchemaVersion=10 (v2.3.9) の未反映 WAL レコードを正確な旧 DTO (UploadJournalEntryV10) で
/// SHA-256 ハッシュチェーン検証・再生してから SchemaVersion=11 へ無損失移行するための固定 WAL レコード。
/// </summary>
internal sealed class UploadJournalWalRecordV10
{
    public long G { get; set; }
    public long Seq { get; set; }
    public string Op { get; set; } = "U";
    public string Id { get; set; } = "";
    public UploadJournalEntryV10? Entry { get; set; }
    public string PrevH { get; set; } = "";
    public string H { get; set; } = "";
}

/// <summary>
/// v2.3.11 (P2-02): SchemaVersion=11 (v2.3.10) の未反映 WAL レコードを正確な旧 DTO (UploadJournalEntryV11) で
/// SHA-256 ハッシュチェーン検証・再生してから SchemaVersion=12 へ無損失移行するための固定 WAL レコード。
/// </summary>
internal sealed class UploadJournalWalRecordV11
{
    public long G { get; set; }
    public long Seq { get; set; }
    public string Op { get; set; } = "U";
    public string Id { get; set; } = "";
    public UploadJournalEntryV11? Entry { get; set; }
    public string PrevH { get; set; } = "";
    public string H { get; set; } = "";
}

internal sealed class UploadJournalWalRecordV12
{
    public long G { get; set; }
    public long Seq { get; set; }
    public string Op { get; set; } = "U";
    public string Id { get; set; } = "";
    public UploadJournalEntryV12? Entry { get; set; }
    public string PrevH { get; set; } = "";
    public string H { get; set; } = "";
}

/// <summary>
/// v2.7.20: SchemaVersion=13（v2.3.12〜v2.7.7、OriginJobId 追加前の 47 プロパティ固定 DTO）。
/// 実出荷版 v2.7.7 のプロパティ名・順序・既定値を完全凍結し、SHA-256 検証および WAL 再生を無損失で行う。
/// </summary>
internal sealed class UploadJournalEntryV13Pre278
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
    public string StagedCurrentMainRemotePath { get; set; } = "";
    public List<string> StagedCurrentMainHistory { get; set; } = new();
    public long OriginalSize { get; set; } = -1;
    public long ExpectedNewSize { get; set; } = -1;
    public UploadJournalState State { get; set; }
    public string OwnerInstanceId { get; set; } = "";
    public int OwnerProcessId { get; set; }
    public long OwnerProcessStartUtcTicks { get; set; }
    public string OwnerSessionId { get; set; } = "";
    public string UpdatedAtUtc { get; set; } = "";
    public string Note { get; set; } = "";
    public LocalBackupRequirement LocalBackupRequirement { get; set; } = LocalBackupRequirement.NotRequired;
    public string LocalBackupPath { get; set; } = "";
    public string LocalBackupSha256 { get; set; } = "";
    public long LocalBackupSize { get; set; } = -1;
    public string LocalBackupSnapshotDir { get; set; } = "";
    public string LocalBackupManifestPath { get; set; } = "";
    public UnknownCauseKind LastUnknownCause { get; set; } = UnknownCauseKind.None;
    public int ReverifyAttemptCount { get; set; }
    public string NextReverifyAfterUtc { get; set; } = "";
    public AutoRecoveryMode LastRecoveryMode { get; set; } = AutoRecoveryMode.Standard;
    public bool UserCanceled { get; set; }
    public ManualReviewReasonCode ManualReviewReasonCode { get; set; } = ManualReviewReasonCode.None;
    public bool PendingStrictApproval { get; set; }
    public string PendingStrictApprovalOperation { get; set; } = "";
    public UploadJournalState? PriorStateBeforeManualReview { get; set; }
    public string LastVerifiedServerSummary { get; set; } = "";
    public string ManualReviewBlockingReason { get; set; } = "";
    public PreservationTransactionPhase PreservationPhase { get; set; } = PreservationTransactionPhase.None;
    public string PreservationDirectory { get; set; } = "";
    public string PreservationManifestPath { get; set; } = "";
    public string PreservationManifestSha256 { get; set; } = "";
    public string LinkedPriorPreservationManifestPath { get; set; } = "";
    public string ExpectedNewSha256 { get; set; } = "";
    public string PriorPreservedEntryId { get; set; } = "";
    public List<string> RetainedServerAuxiliaryPaths { get; set; } = new();

    [JsonIgnore]
    public bool LocalBackupRequired
    {
        get => LocalBackupRequirement == LocalBackupRequirement.Required;
        set => LocalBackupRequirement = value ? LocalBackupRequirement.Required : LocalBackupRequirement.NotRequired;
    }
}

/// <summary>
/// v2.7.20: SchemaVersion=13（v2.7.8〜v2.7.19、OriginJobId 追加後の 48 プロパティ固定 DTO）。
/// </summary>
internal sealed class UploadJournalEntryV13WithOriginJobId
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
    public string StagedCurrentMainRemotePath { get; set; } = "";
    public List<string> StagedCurrentMainHistory { get; set; } = new();
    public long OriginalSize { get; set; } = -1;
    public long ExpectedNewSize { get; set; } = -1;
    public UploadJournalState State { get; set; }
    public string OwnerInstanceId { get; set; } = "";
    public int OwnerProcessId { get; set; }
    public long OwnerProcessStartUtcTicks { get; set; }
    public string OwnerSessionId { get; set; } = "";
    public string OriginJobId { get; set; } = "";
    public string UpdatedAtUtc { get; set; } = "";
    public string Note { get; set; } = "";
    public LocalBackupRequirement LocalBackupRequirement { get; set; } = LocalBackupRequirement.NotRequired;
    public string LocalBackupPath { get; set; } = "";
    public string LocalBackupSha256 { get; set; } = "";
    public long LocalBackupSize { get; set; } = -1;
    public string LocalBackupSnapshotDir { get; set; } = "";
    public string LocalBackupManifestPath { get; set; } = "";
    public UnknownCauseKind LastUnknownCause { get; set; } = UnknownCauseKind.None;
    public int ReverifyAttemptCount { get; set; }
    public string NextReverifyAfterUtc { get; set; } = "";
    public AutoRecoveryMode LastRecoveryMode { get; set; } = AutoRecoveryMode.Standard;
    public bool UserCanceled { get; set; }
    public ManualReviewReasonCode ManualReviewReasonCode { get; set; } = ManualReviewReasonCode.None;
    public bool PendingStrictApproval { get; set; }
    public string PendingStrictApprovalOperation { get; set; } = "";
    public UploadJournalState? PriorStateBeforeManualReview { get; set; }
    public string LastVerifiedServerSummary { get; set; } = "";
    public string ManualReviewBlockingReason { get; set; } = "";
    public PreservationTransactionPhase PreservationPhase { get; set; } = PreservationTransactionPhase.None;
    public string PreservationDirectory { get; set; } = "";
    public string PreservationManifestPath { get; set; } = "";
    public string PreservationManifestSha256 { get; set; } = "";
    public string LinkedPriorPreservationManifestPath { get; set; } = "";
    public string ExpectedNewSha256 { get; set; } = "";
    public string PriorPreservedEntryId { get; set; } = "";
    public List<string> RetainedServerAuxiliaryPaths { get; set; } = new();

    [JsonIgnore]
    public bool LocalBackupRequired
    {
        get => LocalBackupRequirement == LocalBackupRequirement.Required;
        set => LocalBackupRequirement = value ? LocalBackupRequirement.Required : LocalBackupRequirement.NotRequired;
    }
}

internal sealed class UploadJournalWalRecordV13Pre278
{
    public long G { get; set; }
    public long Seq { get; set; }
    public string Op { get; set; } = "U";
    public string Id { get; set; } = "";
    public UploadJournalEntryV13Pre278? Entry { get; set; }
    public string PrevH { get; set; } = "";
    public string H { get; set; } = "";
}

internal sealed class UploadJournalWalRecordV13WithOriginJobId
{
    public long G { get; set; }
    public long Seq { get; set; }
    public string Op { get; set; } = "U";
    public string Id { get; set; } = "";
    public UploadJournalEntryV13WithOriginJobId? Entry { get; set; }
    public string PrevH { get; set; } = "";
    public string H { get; set; } = "";
}

public sealed class UploadJournalDocument
{
    /// <summary>
    /// v2.7.20: SchemaVersion=14。
    /// v2.7.7 以前の Schema 13（47 プロパティ・OriginJobId なし）および v2.7.8〜v2.7.19 の Schema 13（48 プロパティ・OriginJobId あり）を
    /// それぞれの固定 DTO と WAL ハッシュチェーンで厳密検証・無損失移行したうえで、書き手バージョン (WrittenByAppVersion) を永続記録する。
    /// </summary>
    public const int CurrentSchemaVersion = 14;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string WrittenByAppVersion { get; set; } = "";
    public long Generation { get; set; }
    public string UpdatedAtUtc { get; set; } = "";
    public string EntriesSha256 { get; set; } = "";
    public List<UploadJournalEntry> Entries { get; set; } = new();
}

internal enum JournalParseKind
{
    Invalid,
    CurrentSchema,
    OlderVersionedSchema,
    LegacyUnversionedArray,
    UnsupportedFutureSchema,
    IoError
}

/// <summary>
/// 独立クラス化された永続復旧ジャーナル。
/// ・P1-01: SchemaVersion=3 へ更新し、v0.7.6 / v0.7.7 (SchemaVersion=2) の実ハッシュを専用固定DTOで検証して無損失移行
/// ・P1-02: StagedCurrentMainHistory により手動復旧再実行時の既存 .ftpdxcur 情報消失を防止
/// ・P2-09: 世代サイドカー存在環境での未バージョン旧配列JSONの自動移行（世代巻き戻り）を厳格禁止
/// ・P1-05: 排他比較用パス正規化（., .., 重複//, 大文字小文字の保守的比較）で別表記による保護突破を根絶
/// </summary>
internal static class UploadRecoveryJournal
{
    private const string CrossProcessMutexName = @"Local\FTPDX.RecoveryJournal.Lock";
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };
    private static readonly JsonSerializerOptions WalJsonOpts = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    // v2.7.37 (J1 / R2): 同一プロセス・同一接続セッション内の再取得世代を厳密区別しつつ、
    // 完了済みエントリを確実に回収するための統合 claim ライフサイクル管理。
    // ActiveToken == 0 && PendingRepairToken == 0 && InFlightReleaseCount <= 0 で即座に辞書から退役させる。
    private sealed class ClaimLifecycleState
    {
        public long LatestIssuedToken;
        public long ActiveToken;
        public long PendingRepairToken;
        public int InFlightReleaseCount;
    }

    private static readonly object LocalClaimSync = new();
    private static long _nextLocalClaimToken;
    private static readonly Dictionary<string, ClaimLifecycleState> LocalClaimStates = new(StringComparer.Ordinal);
    internal static Action? OnAfterReleaseUnlockBeforeOuterFinallyForTest { get; set; }
    internal static Action? OnBeforeReleaseCatchRecordPendingForTest { get; set; }
    internal static Action? OnBeforeSaveDocumentForTest { get; set; }

    public static readonly string CurrentInstanceId = Guid.NewGuid().ToString("N");
    public static readonly int CurrentProcessId = Environment.ProcessId;
    public static readonly long CurrentProcessStartUtcTicks = ResolveCurrentProcessStartTicks();

    private static string? _journalDirectoryOverride;
    internal static string? JournalDirectoryOverride
    {
        get => _journalDirectoryOverride;
        set
        {
            _journalDirectoryOverride = value;
            InvalidateBatchCacheUnlocked();
        }
    }

    private static int _activeBatchScopeDepth;
    // v2.7.28 (F4): ローカルのスコープ所有数と、外部クロスプロセスロック下での最終永続化成否を分離管理する。
    private static readonly object LocalBatchScopeSync = new();
    private static int _localActiveBatchScopeCount;
    private static bool _pendingBatchFinalization;
    internal static int ActiveBatchScopeDepthForTest { get { lock (LocalBatchScopeSync) return _localActiveBatchScopeCount; } }
    internal static bool HasPendingBatchFinalizationForTest { get { lock (LocalBatchScopeSync) return _pendingBatchFinalization; } }
    internal static int TrackedClaimLifecycleCount { get { lock (LocalClaimSync) return LocalClaimStates.Count; } }
    internal static int ActiveInProcessClaimCount
    {
        get
        {
            lock (LocalClaimSync)
            {
                int cnt = 0;
                foreach (var st in LocalClaimStates.Values) if (st.ActiveToken > 0) cnt++;
                return cnt;
            }
        }
    }
    internal static int PendingClaimReleaseRepairCount
    {
        get
        {
            lock (LocalClaimSync)
            {
                int cnt = 0;
                foreach (var st in LocalClaimStates.Values) if (st.PendingRepairToken > 0) cnt++;
                return cnt;
            }
        }
    }
    internal static bool IsEntryActiveInProcessForTest(string entryId)
    {
        if (string.IsNullOrWhiteSpace(entryId)) return false;
        lock (LocalClaimSync)
        {
            return LocalClaimStates.TryGetValue(entryId, out var st) && st.ActiveToken > 0;
        }
    }

    internal static bool IsEntryTrackedInClaimLifecycleForTest(string entryId)
    {
        if (string.IsNullOrWhiteSpace(entryId)) return false;
        lock (LocalClaimSync)
        {
            return LocalClaimStates.ContainsKey(entryId);
        }
    }
    private static readonly AsyncLocal<Action<TimeSpan>?> CurrentLockWaitObserver = new();
    private static readonly AsyncLocal<Action<TimeSpan>?> CurrentJournalOpObserver = new();
    private static bool _batchBackupSeeded;
    private static bool _batchSidecarPending;
    private static long _batchHighestPersistedGen;
    private static string? _cachedDocPath;
    private static long _cachedDocLength;
    private static long _cachedDocWriteTicks;
    private static bool _cachedGenExists;
    private static long _cachedGenLength;
    private static long _cachedGenWriteTicks;
    private static UploadJournalDocument? _cachedDoc;
    private static Dictionary<string, int>? _cachedEntryIndices;
    private static int _cachedRiskyEntryCount;
    private static bool _securedDirOnce;
    private static string? _securedDirPath;
    private static long _walBaseGen;
    private static long _walSeq;
    private static int _walLineCount;
    private static bool _walAppendBlockedByStaleWalFile;
    private static string _walChainHash = "";
    private static bool _cachedWalExists;
    private static long _cachedWalLength;
    private static long _cachedWalWriteTicks;
    private static int _walAppendCount;
    private static int _walCompactionCount;
    private const int DefaultWalCompactionThreshold = 256;
    private const int AdaptiveLowActiveWalCompactionThreshold = 1024;
    private const int AdaptiveLowActiveEntryCeiling = 32;
    private const int MaxRetainedWalScratchCapacity = 65536;
    private static ArrayBufferWriter<byte>? _walEntryUtf8Buf;
    private static ArrayBufferWriter<byte>? _walHashInputBuf;
    private static ArrayBufferWriter<byte>? _walLineBuf;
    private static Utf8JsonWriter? _walEntryWriter;
    private static Utf8JsonWriter? _walLineWriter;

    internal static int? WalCompactionThresholdOverride { get; set; }
    internal static int WalAppendCount => Volatile.Read(ref _walAppendCount);
    internal static int WalCompactionCount => Volatile.Read(ref _walCompactionCount);
    internal static void ResetMetricsForTest()
    {
        Interlocked.Exchange(ref _walAppendCount, 0);
        Interlocked.Exchange(ref _walCompactionCount, 0);
    }

    internal static int ResolveEffectiveWalCompactionThreshold(int activeEntryCount)
    {
        if (WalCompactionThresholdOverride.HasValue)
        {
            return Math.Max(2, WalCompactionThresholdOverride.Value);
        }
        return activeEntryCount <= AdaptiveLowActiveEntryCeiling
            ? AdaptiveLowActiveWalCompactionThreshold
            : DefaultWalCompactionThreshold;
    }

    private static ArrayBufferWriter<byte> AcquireScratchBufferUnlocked(ref ArrayBufferWriter<byte>? slot, int initialCapacity)
    {
        if (slot == null || slot.Capacity > MaxRetainedWalScratchCapacity)
        {
            slot = new ArrayBufferWriter<byte>(initialCapacity);
        }
        else
        {
            slot.ResetWrittenCount();
        }
        return slot;
    }

    // P3-01 (v2.1.0 review / v2.2.0): 64KB を超過した一時巨大バッファを次回呼び出しまで残留させず即座に解放する
    internal static void TrimOversizedWalScratchBuffersUnlocked()
    {
        if (_walEntryUtf8Buf != null && _walEntryUtf8Buf.Capacity > MaxRetainedWalScratchCapacity)
        {
            _walEntryUtf8Buf = null;
            try { _walEntryWriter?.Dispose(); } catch { }
            _walEntryWriter = null;
        }
        if (_walHashInputBuf != null && _walHashInputBuf.Capacity > MaxRetainedWalScratchCapacity)
        {
            _walHashInputBuf = null;
        }
        if (_walLineBuf != null && _walLineBuf.Capacity > MaxRetainedWalScratchCapacity)
        {
            _walLineBuf = null;
            try { _walLineWriter?.Dispose(); } catch { }
            _walLineWriter = null;
        }
    }

    internal static int MaxRetainedWalScratchBufferCapacityForTest =>
        Math.Max(
            Math.Max(_walEntryUtf8Buf?.Capacity ?? 0, _walHashInputBuf?.Capacity ?? 0),
            _walLineBuf?.Capacity ?? 0);

    private static void AppendUtf8String(ArrayBufferWriter<byte> buf, string value)
    {
        if (string.IsNullOrEmpty(value)) return;
        int maxBytes = Utf8NoBom.GetMaxByteCount(value.Length);
        Span<byte> dest = buf.GetSpan(maxBytes);
        int written = Utf8NoBom.GetBytes(value.AsSpan(), dest);
        buf.Advance(written);
    }

    private static void AppendAsciiByte(ArrayBufferWriter<byte> buf, byte b)
    {
        Span<byte> dest = buf.GetSpan(1);
        dest[0] = b;
        buf.Advance(1);
    }

    private static void AppendInt64Ascii(ArrayBufferWriter<byte> buf, long value)
    {
        Span<byte> dest = buf.GetSpan(24);
        if (!Utf8Formatter.TryFormat(value, dest, out int written))
        {
            AppendUtf8String(buf, value.ToString(CultureInfo.InvariantCulture));
            return;
        }
        buf.Advance(written);
    }

    private static string FormatSha256LowerHex(ReadOnlySpan<byte> hashBytes)
    {
        const string hex = "0123456789abcdef";
        Span<char> chars = stackalloc char[64];
        for (int i = 0; i < 32; i++)
        {
            byte b = hashBytes[i];
            chars[i * 2] = hex[b >> 4];
            chars[i * 2 + 1] = hex[b & 0x0F];
        }
        return new string(chars);
    }

    private sealed class BatchScopeHandle : IDisposable
    {
        private readonly Action<TimeSpan>? _prevLockObserver;
        private readonly Action<TimeSpan>? _prevOpObserver;
        private int _disposed;
        public BatchScopeHandle(Action<TimeSpan>? prevLockObserver, Action<TimeSpan>? prevOpObserver)
        {
            _prevLockObserver = prevLockObserver;
            _prevOpObserver = prevOpObserver;
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { EndBatchScopeStrict(); }
            finally
            {
                CurrentLockWaitObserver.Value = _prevLockObserver;
                CurrentJournalOpObserver.Value = _prevOpObserver;
            }
        }
    }

    private static void InvalidateBatchCacheUnlocked()
    {
        _cachedDoc = null;
        _cachedEntryIndices = null;
        _cachedRiskyEntryCount = 0;
        _cachedDocPath = null;
        _cachedDocLength = 0;
        _cachedDocWriteTicks = 0;
        _cachedGenExists = false;
        _cachedGenLength = 0;
        _cachedGenWriteTicks = 0;
        _cachedWalExists = false;
        _cachedWalLength = 0;
        _cachedWalWriteTicks = 0;
        _walBaseGen = 0;
        _walSeq = 0;
        _walLineCount = 0;
        _walChainHash = "";
        _batchBackupSeeded = false;
    }

    private static string ComputeWalGenesisHash(long baseGen)
        => ComputeSha256Hex($"URJ-WAL-V1|{baseGen}");

    private static string ComputeWalRecordHash(UploadJournalWalRecord rec)
    {
        string entryJson = rec.Entry != null ? JsonSerializer.Serialize(rec.Entry, WalJsonOpts) : "";
        return ComputeWalRecordHashFromEntryJson(rec.PrevH, rec.G, rec.Seq, rec.Op, rec.Id, entryJson);
    }

    private static string ComputeWalRecordHashFromEntryJson(string prevH, long gen, long seq, string op, string id, string entryJson)
        => ComputeSha256Hex($"{prevH}|{gen}|{seq}|{op}|{id}|{entryJson}");

    private static void RebuildCachedEntryIndexUnlocked(UploadJournalDocument doc)
    {
        var map = new Dictionary<string, int>(doc.Entries.Count, StringComparer.Ordinal);
        int risky = 0;
        for (int i = 0; i < doc.Entries.Count; i++)
        {
            var e = doc.Entries[i];
            if (!string.IsNullOrEmpty(e.Id)) map[e.Id] = i;
            if (IsRiskyJournalEntry(e)) risky++;
        }
        _cachedEntryIndices = map;
        _cachedRiskyEntryCount = risky;
    }

    private static int FindEntryIndexFastUnlocked(UploadJournalDocument doc, string entryId)
    {
        if (ReferenceEquals(doc, _cachedDoc) && _cachedEntryIndices != null &&
            _cachedEntryIndices.TryGetValue(entryId, out int idx) &&
            idx >= 0 && idx < doc.Entries.Count &&
            string.Equals(doc.Entries[idx].Id, entryId, StringComparison.Ordinal))
        {
            return idx;
        }
        return doc.Entries.FindIndex(x => string.Equals(x.Id, entryId, StringComparison.Ordinal));
    }

    private static void CaptureBatchCacheStatUnlocked(UploadJournalDocument doc, bool walOnlyUpdate = false)
    {
        try
        {
            if (walOnlyUpdate && ReferenceEquals(_cachedDoc, doc) && string.Equals(_cachedDocPath, JournalPath, StringComparison.OrdinalIgnoreCase))
            {
                var wfi = new FileInfo(WalPath);
                _cachedWalExists = wfi.Exists;
                _cachedWalLength = wfi.Exists ? wfi.Length : 0;
                _cachedWalWriteTicks = wfi.Exists ? wfi.LastWriteTimeUtc.Ticks : 0;
                return;
            }
            var fi = new FileInfo(JournalPath);
            var gfi = new FileInfo(GenerationSidecarPath);
            var wfiAll = new FileInfo(WalPath);
            _cachedDoc = doc;
            _cachedDocPath = JournalPath;
            _cachedDocLength = fi.Exists ? fi.Length : 0;
            _cachedDocWriteTicks = fi.Exists ? fi.LastWriteTimeUtc.Ticks : 0;
            _cachedGenExists = gfi.Exists;
            _cachedGenLength = gfi.Exists ? gfi.Length : 0;
            _cachedGenWriteTicks = gfi.Exists ? gfi.LastWriteTimeUtc.Ticks : 0;
            _cachedWalExists = wfiAll.Exists;
            _cachedWalLength = wfiAll.Exists ? wfiAll.Length : 0;
            _cachedWalWriteTicks = wfiAll.Exists ? wfiAll.LastWriteTimeUtc.Ticks : 0;
            RebuildCachedEntryIndexUnlocked(doc);
        }
        catch
        {
            InvalidateBatchCacheUnlocked();
        }
    }

    private static ClaimLifecycleState GetOrCreateClaimStateLocked(string entryId)
    {
        if (!LocalClaimStates.TryGetValue(entryId, out var st))
        {
            st = new ClaimLifecycleState();
            LocalClaimStates[entryId] = st;
        }
        return st;
    }

    private static void TryRetireClaimStateLocked(string entryId, ClaimLifecycleState st)
    {
        // v2.7.37 (J1): active claim・修復予約・実行中 Release のすべてが 0 になった時点でのみ辞書から完全回収する。
        // _nextLocalClaimToken はプロセス全体で単調増加しリセットしないため、退役後に再取得されても新世代 > 旧世代が常に保証される。
        if (st.ActiveToken == 0 && st.PendingRepairToken == 0 && st.InFlightReleaseCount <= 0)
        {
            LocalClaimStates.Remove(entryId);
        }
    }

    private static bool HasAnyPendingClaimReleaseRepairs()
    {
        lock (LocalClaimSync)
        {
            foreach (var st in LocalClaimStates.Values)
            {
                if (st.PendingRepairToken > 0) return true;
            }
            return false;
        }
    }

    private static long IssueAndMarkActiveClaimToken(string entryId)
    {
        long tok = Interlocked.Increment(ref _nextLocalClaimToken);
        if (string.IsNullOrWhiteSpace(entryId)) return tok;
        lock (LocalClaimSync)
        {
            var st = GetOrCreateClaimStateLocked(entryId);
            st.LatestIssuedToken = tok;
            st.ActiveToken = tok;
            // v2.7.33 (R2): 新世代の所有権取得確定時に、当該エントリへの古い解除失敗予約を原子的に無効化する
            st.PendingRepairToken = 0;
        }
        return tok;
    }

    private static void CommitPendingRepairRemovals(IReadOnlyList<(string Id, long Token)> keys)
    {
        if (keys == null || keys.Count == 0) return;
        lock (LocalClaimSync)
        {
            foreach (var (id, tok) in keys)
            {
                if (LocalClaimStates.TryGetValue(id, out var st) && st.PendingRepairToken == tok)
                {
                    st.PendingRepairToken = 0;
                    TryRetireClaimStateLocked(id, st);
                }
            }
        }
    }

    private static int RepairPendingClaimReleasesUnlocked(
        UploadJournalDocument doc,
        out List<(string Id, long Token)> repairedKeysToCommitAfterSave,
        out List<(string Id, long Token)> obsoleteKeysToRemoveNow)
    {
        repairedKeysToCommitAfterSave = new List<(string Id, long Token)>();
        obsoleteKeysToRemoveNow = new List<(string Id, long Token)>();
        var snapshotList = new List<(string Id, long Token)>();
        lock (LocalClaimSync)
        {
            foreach (var kv in LocalClaimStates)
            {
                if (kv.Value.PendingRepairToken > 0)
                {
                    snapshotList.Add((kv.Key, kv.Value.PendingRepairToken));
                }
            }
        }
        if (snapshotList.Count == 0) return 0;

        int repaired = 0;
        foreach (var (rid, failedToken) in snapshotList)
        {
            // v2.7.33 (R2) / v2.7.37 (J1): 現在稼働中の claim または新世代へ移行済みのエントリは絶対にディスク所有権を消去しない
            bool skipActiveOrSuperseded = false;
            bool isSupersededObsolete = false;
            lock (LocalClaimSync)
            {
                if (LocalClaimStates.TryGetValue(rid, out var st))
                {
                    if (st.ActiveToken > 0)
                    {
                        skipActiveOrSuperseded = true;
                        if (failedToken > 0 && st.ActiveToken != failedToken)
                        {
                            isSupersededObsolete = true;
                        }
                    }
                    else if (failedToken > 0 && st.LatestIssuedToken > failedToken)
                    {
                        skipActiveOrSuperseded = true;
                        isSupersededObsolete = true;
                    }
                }
            }
            if (skipActiveOrSuperseded)
            {
                if (isSupersededObsolete) obsoleteKeysToRemoveNow.Add((rid, failedToken));
                continue;
            }

            int idx = doc.Entries.FindIndex(x => string.Equals(x.Id, rid, StringComparison.Ordinal));
            if (idx < 0)
            {
                obsoleteKeysToRemoveNow.Add((rid, failedToken));
                continue;
            }
            var entry = doc.Entries[idx];
            if (string.Equals(entry.OwnerInstanceId, CurrentInstanceId, StringComparison.Ordinal))
            {
                entry.OwnerInstanceId = "";
                entry.OwnerProcessId = 0;
                entry.OwnerProcessStartUtcTicks = 0;
                entry.UpdatedAtUtc = DateTime.UtcNow.ToString("O");
                doc.Entries[idx] = entry;
                repaired++;
                repairedKeysToCommitAfterSave.Add((rid, failedToken));
            }
            else
            {
                obsoleteKeysToRemoveNow.Add((rid, failedToken));
            }
        }
        return repaired;
    }

    public static int RepairPendingClaimReleasesStrict()
    {
        if (!HasAnyPendingClaimReleaseRepairs()) return 0;
        return ExecuteWithLock(() =>
        {
            var doc = LoadDocumentStrictUnlocked();
            int repaired = RepairPendingClaimReleasesUnlocked(doc, out var repairedKeys, out var obsoleteKeys);
            CommitPendingRepairRemovals(obsoleteKeys);
            if (repaired > 0)
            {
                SaveDocumentStrictUnlocked(doc, forceCompactWal: true, requireDurableFlush: true);
                CommitPendingRepairRemovals(repairedKeys);
            }
            return repaired;
        });
    }

    private static void FinalizeBatchUnderCrossProcessLockUnlocked()
    {
        bool walExistsOnDisk = PathExistsOrThrowIfInaccessible(WalPath);
        if (_walLineCount > 0 || walExistsOnDisk || HasAnyPendingClaimReleaseRepairs())
        {
            InvalidateBatchCacheUnlocked();
            var latestDoc = LoadDocumentStrictUnlocked();
            int repairedClaims = RepairPendingClaimReleasesUnlocked(latestDoc, out var repairedKeys, out var obsoleteKeys);
            CommitPendingRepairRemovals(obsoleteKeys);
            if (_walLineCount > 0 || repairedClaims > 0)
            {
                SaveDocumentStrictUnlocked(latestDoc, forceCompactWal: true, requireDurableFlush: true);
                CommitPendingRepairRemovals(repairedKeys);
            }
            else if (_batchSidecarPending && _batchHighestPersistedGen > 0)
            {
                long liveSidecar = ReadGenerationSidecarStrict() ?? 0;
                if (_batchHighestPersistedGen > liveSidecar)
                {
                    WriteGenerationSidecarAtomic(_batchHighestPersistedGen, durableFlushToDisk: true);
                }
            }
        }
        else
        {
            _walAppendBlockedByStaleWalFile = false;
            if (_batchSidecarPending && _batchHighestPersistedGen > 0)
            {
                long liveSidecar = ReadGenerationSidecarStrict() ?? 0;
                if (_batchHighestPersistedGen > liveSidecar)
                {
                    WriteGenerationSidecarAtomic(_batchHighestPersistedGen, durableFlushToDisk: true);
                }
            }
        }

        _batchSidecarPending = false;
        _batchHighestPersistedGen = 0;
        _batchBackupSeeded = false;
        InvalidateBatchCacheUnlocked();
    }

    public static IDisposable BeginBatchScope(Action<TimeSpan>? onLockWaitMeasured = null, Action<TimeSpan>? onJournalOpMeasured = null)
    {
        var prevLockObs = CurrentLockWaitObserver.Value;
        var prevOpObs = CurrentJournalOpObserver.Value;
        if (onLockWaitMeasured != null) CurrentLockWaitObserver.Value = onLockWaitMeasured;
        if (onJournalOpMeasured != null) CurrentJournalOpObserver.Value = onJournalOpMeasured;
        try
        {
            ExecuteWithLock(() =>
            {
                bool hadPendingPriorFinalization;
                int newDepth;
                lock (LocalBatchScopeSync)
                {
                    hadPendingPriorFinalization = _pendingBatchFinalization && _localActiveBatchScopeCount == 0;
                    newDepth = _localActiveBatchScopeCount + 1;
                }
                if (hadPendingPriorFinalization)
                {
                    FinalizeBatchUnderCrossProcessLockUnlocked();
                    lock (LocalBatchScopeSync)
                    {
                        if (_localActiveBatchScopeCount == 0) _pendingBatchFinalization = false;
                    }
                }
                lock (LocalBatchScopeSync)
                {
                    _localActiveBatchScopeCount++;
                    _activeBatchScopeDepth = _localActiveBatchScopeCount;
                    newDepth = _localActiveBatchScopeCount;
                }
                if (newDepth == 1)
                {
                    _batchBackupSeeded = false;
                    _batchSidecarPending = false;
                    _batchHighestPersistedGen = 0;
                    InvalidateBatchCacheUnlocked();
                }
                return true;
            });
            return new BatchScopeHandle(prevLockObs, prevOpObs);
        }
        catch
        {
            CurrentLockWaitObserver.Value = prevLockObs;
            CurrentJournalOpObserver.Value = prevOpObs;
            throw;
        }
    }

    private static void EndBatchScopeStrict()
    {
        bool shouldFinalize;
        lock (LocalBatchScopeSync)
        {
            if (_localActiveBatchScopeCount > 0) _localActiveBatchScopeCount--;
            _activeBatchScopeDepth = _localActiveBatchScopeCount;
            shouldFinalize = _localActiveBatchScopeCount == 0;
            if (shouldFinalize) _pendingBatchFinalization = true;
        }
        if (!shouldFinalize) return;

        ExecuteWithLock(() =>
        {
            lock (LocalBatchScopeSync)
            {
                if (_localActiveBatchScopeCount > 0) return true;
            }
            FinalizeBatchUnderCrossProcessLockUnlocked();
            lock (LocalBatchScopeSync)
            {
                if (_localActiveBatchScopeCount == 0) _pendingBatchFinalization = false;
            }
            return true;
        });
    }

    private static string EffectiveDirectory => string.IsNullOrWhiteSpace(JournalDirectoryOverride)
        ? PlatformServices.AppDataPaths.GetAppDataDirectory()
        : JournalDirectoryOverride!;

    public static string JournalPath => Path.Combine(EffectiveDirectory, "recovery_journal.json");
    public static string BackupJournalPath => JournalPath + ".bak";
    public static string GenerationSidecarPath => Path.Combine(EffectiveDirectory, "recovery_journal.gen");
    public static string WalPath => Path.Combine(EffectiveDirectory, "recovery_journal.wal");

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
                ex,
                journalFailureKind: JournalLoadFailureKind.IoOrPermissionError);
        }
    }

    public static void MarkActiveInProcess(string entryId) => _ = IssueAndMarkActiveClaimToken(entryId);

    public static void UnmarkActiveInProcess(string entryId)
        => UnmarkActiveInProcess(entryId, expectedClaimToken: 0);

    public static void UnmarkActiveInProcess(string entryId, long expectedClaimToken)
    {
        if (string.IsNullOrWhiteSpace(entryId)) return;
        lock (LocalClaimSync)
        {
            if (!LocalClaimStates.TryGetValue(entryId, out var st)) return;
            if (expectedClaimToken <= 0 || st.ActiveToken == expectedClaimToken)
            {
                st.ActiveToken = 0;
                TryRetireClaimStateLocked(entryId, st);
            }
        }
    }

    public static OwnerLivenessState GetOwnerLiveness(UploadJournalEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.OwnerInstanceId) && entry.OwnerProcessId <= 0)
        {
            return OwnerLivenessState.Dead;
        }

        if (string.Equals(entry.OwnerInstanceId, CurrentInstanceId, StringComparison.Ordinal))
        {
            bool isActive;
            lock (LocalClaimSync)
            {
                isActive = !string.IsNullOrWhiteSpace(entry.Id) &&
                           LocalClaimStates.TryGetValue(entry.Id, out var st) &&
                           st.ActiveToken > 0;
            }
            return isActive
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
                    return OwnerLivenessState.Dead;
                }
            }
            return OwnerLivenessState.Live;
        }
        catch (ArgumentException)
        {
            return OwnerLivenessState.Dead;
        }
        catch
        {
            return OwnerLivenessState.Unknown;
        }
    }

    /// <summary>
    /// P1-01 (v0.7.30): Host が未設定で ResourceKey が構造化形式(v2:...)の場合、
    /// Host / Port / User を復元補完し、旧版互換 ResourceKey へ変換しても一意識別情報を失わないようにする。
    /// </summary>
    internal static void EnsureHostFieldsFromStructuredResourceKey(UploadJournalEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Host) &&
            !string.IsNullOrWhiteSpace(entry.ResourceKey) &&
            FtpTransferEngine.TryDecodeStructuredResourceKey(entry.ResourceKey, out string dh, out int dp, out string du))
        {
            entry.Host = dh;
            entry.Port = dp;
            entry.User = du;
        }
    }

    /// <summary>
    /// P1-01 (v0.7.30): 永続保存用の旧版互換 ResourceKey (host|port|user) を解決する。
    /// v0.7.26 以前の旧版プロセスはディスク上の entry.ResourceKey を単純連結形式でそのまま照合するため、
    /// 永続化時は常に旧版互換キーを保存しつつ、新版内部では ResolveEntryResourceKey (Host/Port/User からの v2:... 正規化キー) で厳密識別する。
    /// </summary>
    private static bool IsNonFtpProtocolResourceKey(string? key)
        => !string.IsNullOrWhiteSpace(key) &&
           (key.StartsWith("sftp:", StringComparison.Ordinal) ||
            key.StartsWith("webdav:", StringComparison.Ordinal) ||
            key.StartsWith("s3:", StringComparison.Ordinal));

    private static bool TryReadLengthPrefixedToken(string input, ref int pos, out string value)
    {
        value = "";
        int colon = input.IndexOf(':', pos);
        if (colon <= pos) return false;
        if (!int.TryParse(input[pos..colon], out int len) || len < 0) return false;
        int start = colon + 1;
        if (start + len > input.Length) return false;
        value = input.Substring(start, len);
        pos = start + len;
        return true;
    }

    private static bool TryReadIntUntilPipe(string input, ref int pos, out int value)
    {
        value = 0;
        int pipe = input.IndexOf('|', pos);
        if (pipe <= pos) return false;
        if (!int.TryParse(input[pos..pipe], out value) || value <= 0) return false;
        pos = pipe + 1;
        return true;
    }

    /// <summary>
    /// P1-01 (v0.9.3): v0.9.0 が永続保存した旧形式の S3 (5フィールド: bucket入り) および
    /// WebDAV (4フィールド: basePath入り) の ResourceKey を検出し、新形式の ResourceKey・SiteKey・
    /// 展開用パスプレフィックスへ無損失変換する。現行形式(v0.9.1+)や FTP/SFTP は false を返す（冪等）。
    /// </summary>
    internal static bool TryParseLegacyV090MultiProtocolResourceKey(
        string? rawResourceKey,
        out string migratedResourceKey,
        out string pathPrefixToPrepend,
        out string migratedSiteKey)
    {
        migratedResourceKey = "";
        pathPrefixToPrepend = "";
        migratedSiteKey = "";
        if (string.IsNullOrWhiteSpace(rawResourceKey)) return false;

        if (rawResourceKey.StartsWith("s3:", StringComparison.Ordinal))
        {
            int schemeEnd = rawResourceKey.IndexOf(':', 3);
            if (schemeEnd <= 3) return false;
            string scheme = rawResourceKey[3..schemeEnd];
            if (scheme is not ("http" or "https")) return false;

            int pos = schemeEnd + 1;
            if (!TryReadLengthPrefixedToken(rawResourceKey, ref pos, out string ep)) return false;
            if (pos >= rawResourceKey.Length || rawResourceKey[pos] != '|') return false;
            pos++;
            if (!TryReadIntUntilPipe(rawResourceKey, ref pos, out int port)) return false;
            if (!TryReadLengthPrefixedToken(rawResourceKey, ref pos, out string reg)) return false;
            if (pos >= rawResourceKey.Length || rawResourceKey[pos] != '|') return false;
            pos++;
            if (!TryReadLengthPrefixedToken(rawResourceKey, ref pos, out string fourth)) return false;

            // 4フィールドで終端している場合は既に v0.9.1+ の現行形式
            if (pos == rawResourceKey.Length) return false;
            if (rawResourceKey[pos] != '|') return false;
            pos++;
            if (!TryReadLengthPrefixedToken(rawResourceKey, ref pos, out string ak)) return false;
            if (pos != rawResourceKey.Length) return false;

            string normEp = S3RemoteStorageClient.NormalizeEndpointHost(ep).ToLowerInvariant();
            string normReg = (string.IsNullOrWhiteSpace(reg) ? "ap-northeast-1" : reg.Trim()).ToLowerInvariant();
            string normBucket = (fourth ?? "").Trim().Trim('/');
            string normAk = (ak ?? "").Trim();

            migratedResourceKey = $"s3:{scheme}:{normEp.Length}:{normEp}|{port}|{normReg.Length}:{normReg}|{normAk.Length}:{normAk}";
            pathPrefixToPrepend = string.IsNullOrEmpty(normBucket) ? "" : $"/{normBucket}";
            migratedSiteKey = $"{migratedResourceKey}|bk:{normBucket.Length}:{normBucket}|{(int)EncryptionOption.AmazonS3}";
            return true;
        }

        if (rawResourceKey.StartsWith("webdav:", StringComparison.Ordinal))
        {
            int schemeEnd = rawResourceKey.IndexOf(':', 7);
            if (schemeEnd <= 7) return false;
            string scheme = rawResourceKey[7..schemeEnd];
            if (scheme is not ("http" or "https")) return false;

            int pos = schemeEnd + 1;
            if (!TryReadLengthPrefixedToken(rawResourceKey, ref pos, out string host)) return false;
            if (pos >= rawResourceKey.Length || rawResourceKey[pos] != '|') return false;
            pos++;
            if (!TryReadIntUntilPipe(rawResourceKey, ref pos, out int port)) return false;
            if (!TryReadLengthPrefixedToken(rawResourceKey, ref pos, out string third)) return false;

            // 3フィールドで終端している場合は既に v0.9.1+ の現行形式
            if (pos == rawResourceKey.Length) return false;
            if (rawResourceKey[pos] != '|') return false;
            pos++;
            if (!TryReadLengthPrefixedToken(rawResourceKey, ref pos, out string user)) return false;
            if (pos != rawResourceKey.Length) return false;

            string normHost = WebDavRemoteStorageClient.NormalizeHostOnly(host).ToLowerInvariant();
            string normBp = WebDavRemoteStorageClient.NormalizeWebDavBasePath(third);
            string normUser = (user ?? "").Trim();
            int encInt = scheme == "http" ? (int)EncryptionOption.WebDavHttp : (int)EncryptionOption.WebDavHttps;

            migratedResourceKey = $"webdav:{scheme}:{normHost.Length}:{normHost}|{port}|{normUser.Length}:{normUser}";
            pathPrefixToPrepend = normBp == "/" ? "" : normBp;
            migratedSiteKey = $"{migratedResourceKey}|bp:{normBp.Length}:{normBp}|{encInt}";
            return true;
        }

        return false;
    }

    private static string PrependCanonicalPrefixIfNeeded(string? rawPath, string pathPrefix)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return rawPath ?? "";
        string exact = FtpTransferEngine.ValidateExactRemotePath(rawPath);
        if (string.IsNullOrEmpty(pathPrefix) || pathPrefix == "/") return exact;
        return exact == "/" ? pathPrefix : $"{pathPrefix}{exact}";
    }

    /// <summary>
    /// P1-01 (v0.9.3): 単一ジャーナルエントリが v0.9.0 旧形式の S3/WebDAV 記録であれば、
    /// ResourceKey・SiteKey・全リモートパス(MAIN/SECONDARY/TEMP/OLD/CUR/HIST)を新形式へ移行する。
    /// </summary>
    internal static bool MigrateLegacyV090MultiProtocolEntryInPlace(UploadJournalEntry entry)
    {
        if (entry == null) return false;
        if (!TryParseLegacyV090MultiProtocolResourceKey(
                entry.ResourceKey,
                out string newResKey,
                out string pathPrefix,
                out string newSiteKey))
        {
            return false;
        }

        entry.ResourceKey = newResKey;
        if (!string.IsNullOrEmpty(newSiteKey))
        {
            entry.SiteKey = newSiteKey;
        }

        if (!string.IsNullOrEmpty(pathPrefix))
        {
            entry.RemotePath = PrependCanonicalPrefixIfNeeded(entry.RemotePath, pathPrefix);
            entry.SecondaryRemotePath = PrependCanonicalPrefixIfNeeded(entry.SecondaryRemotePath, pathPrefix);
            entry.TempRemotePath = PrependCanonicalPrefixIfNeeded(entry.TempRemotePath, pathPrefix);
            entry.OldRemotePath = PrependCanonicalPrefixIfNeeded(entry.OldRemotePath, pathPrefix);
            entry.StagedCurrentMainRemotePath = PrependCanonicalPrefixIfNeeded(entry.StagedCurrentMainRemotePath, pathPrefix);
            if (entry.StagedCurrentMainHistory != null && entry.StagedCurrentMainHistory.Count > 0)
            {
                for (int i = 0; i < entry.StagedCurrentMainHistory.Count; i++)
                {
                    entry.StagedCurrentMainHistory[i] = PrependCanonicalPrefixIfNeeded(entry.StagedCurrentMainHistory[i], pathPrefix);
                }
            }
        }
        return true;
    }

    public static string ResolvePersistedCompatibleResourceKey(UploadJournalEntry entry)
    {
        if (IsNonFtpProtocolResourceKey(entry.ResourceKey))
        {
            return TryParseLegacyV090MultiProtocolResourceKey(entry.ResourceKey, out string migratedRk, out _, out _)
                ? migratedRk
                : entry.ResourceKey;
        }
        if (!string.IsNullOrWhiteSpace(entry.Host) && entry.Port > 0)
        {
            return FtpTransferEngine.BuildLegacyResourceKey(entry.Host, entry.Port, entry.User ?? "");
        }
        if (!string.IsNullOrWhiteSpace(entry.ResourceKey))
        {
            if (FtpTransferEngine.TryDecodeStructuredResourceKey(entry.ResourceKey, out string dh, out int dp, out string du))
            {
                return FtpTransferEngine.BuildLegacyResourceKey(dh, dp, du);
            }
            return entry.ResourceKey;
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
    /// P1-01: 新版内部で使用する正規化 ResourceKey（'|' 含有時は v2:... 構造化形式）を解決する。
    /// Host・Port・User が記録されている場合は旧形式 ResourceKey を優先せず正規キーを確定する。
    /// </summary>
    public static string ResolveEntryResourceKey(UploadJournalEntry entry)
    {
        if (IsNonFtpProtocolResourceKey(entry.ResourceKey))
        {
            return TryParseLegacyV090MultiProtocolResourceKey(entry.ResourceKey, out string migratedRk, out _, out _)
                ? migratedRk
                : entry.ResourceKey;
        }
        if (!string.IsNullOrWhiteSpace(entry.Host) && entry.Port > 0)
        {
            return FtpTransferEngine.BuildResourceKey(entry.Host, entry.Port, entry.User ?? "");
        }
        if (!string.IsNullOrWhiteSpace(entry.ResourceKey)) return entry.ResourceKey;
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
    /// P1-01: 復旧ジャーナルのエントリが対象リソースキー(新形式 v2:... または旧形式 host|port|user)と一致するか判定する。
    /// ・Host/Port/User があるエントリは正規 ResourceKey で厳密一致する（旧版が書いた旧形式 ResourceKey も正しく認識）
    /// ・Host 未記録の超旧版エントリが旧形式 ResourceKey のみを持つ場合も、対象リソースの旧形式キーと照合して保護漏れを防ぐ
    /// </summary>
    public static bool EntryMatchesResourceKey(UploadJournalEntry entry, string targetResourceKey)
    {
        if (string.IsNullOrWhiteSpace(targetResourceKey)) return false;

        string resolved = ResolveEntryResourceKey(entry);
        if (string.Equals(resolved, targetResourceKey, StringComparison.Ordinal))
        {
            return true;
        }

        // 旧版プロセスやテストが旧形式キーで検索した場合も、正規化済みエントリの旧形式表現と照合する
        if (FtpTransferEngine.TryDecodeStructuredResourceKey(resolved, out string eh, out int ep, out string eu))
        {
            string entryLegacy = FtpTransferEngine.BuildLegacyResourceKey(eh, ep, eu);
            if (string.Equals(entryLegacy, targetResourceKey, StringComparison.Ordinal))
            {
                return true;
            }
        }

        // Host 未記録の旧形式エントリのみ、対象 v2:... キーの旧形式表現と照合して保護記録の見落としを防止する
        if (string.IsNullOrWhiteSpace(entry.Host) &&
            FtpTransferEngine.TryDecodeStructuredResourceKey(targetResourceKey, out string th, out int tp, out string tu))
        {
            string targetLegacy = FtpTransferEngine.BuildLegacyResourceKey(th, tp, tu);
            if (string.Equals(resolved, targetLegacy, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public static string CanonicalizeRemotePathForLockComparison(string rawPath)
    {
        string exact = FtpTransferEngine.ValidateExactRemotePath(rawPath);
        var parts = exact.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>(parts.Length);
        foreach (string seg in parts)
        {
            if (seg == ".") continue;
            if (seg == "..")
            {
                if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                continue;
            }
            stack.Add(seg);
        }
        return stack.Count == 0 ? "/" : "/" + string.Join("/", stack);
    }

    public static bool RemotePathsConflict(string opPath, bool opIsDir, string protectedPath)
    {
        if (string.IsNullOrWhiteSpace(opPath) || string.IsNullOrWhiteSpace(protectedPath)) return false;

        string a = CanonicalizeRemotePathForLockComparison(opPath);
        string b = CanonicalizeRemotePathForLockComparison(protectedPath);

        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;

        if (opIsDir)
        {
            if (a == "/") return true;
            if (b.StartsWith(a + "/", StringComparison.OrdinalIgnoreCase)) return true;
        }

        if (b == "/" || a.StartsWith(b + "/", StringComparison.OrdinalIgnoreCase))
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
        if (!string.IsNullOrWhiteSpace(entry.StagedCurrentMainRemotePath) &&
            RemotePathsConflict(opPath, opIsDir, entry.StagedCurrentMainRemotePath)) return true;

        if (entry.StagedCurrentMainHistory != null)
        {
            foreach (string histPath in entry.StagedCurrentMainHistory)
            {
                if (!string.IsNullOrWhiteSpace(histPath) && RemotePathsConflict(opPath, opIsDir, histPath))
                {
                    return true;
                }
            }
        }

        if (entry.RemotePathIsDirectory && RemotePathsConflict(entry.RemotePath, true, opPath)) return true;
        return false;
    }

    private static T ExecuteWithLock<T>(Func<T> action)
    {
        string mutexName = string.IsNullOrWhiteSpace(JournalDirectoryOverride)
            ? CrossProcessMutexName
            : $"Local\\FTPDX.RecoveryJournal.{ComputeSha256Hex(JournalDirectoryOverride!)[..12]}";

        var lockObserver = CurrentLockWaitObserver.Value;
        var opObserver = CurrentJournalOpObserver.Value;
        var totalSw = (lockObserver != null || opObserver != null) ? Stopwatch.StartNew() : null;
        bool enteredAction = false;
        try
        {
            if (totalSw == null)
            {
                return PlatformServices.CrossProcessLock.ExecuteWithLock(
                    mutexName,
                    EffectiveDirectory,
                    TimeSpan.FromSeconds(10),
                    "復旧ジャーナルのプロセス間ロックを10秒以内に取得できませんでした。",
                    () =>
                    {
                        enteredAction = true;
                        return action();
                    });
            }
            return PlatformServices.CrossProcessLock.ExecuteWithLock(
                mutexName,
                EffectiveDirectory,
                TimeSpan.FromSeconds(10),
                "復旧ジャーナルのプロセス間ロックを10秒以内に取得できませんでした。",
                () =>
                {
                    lockObserver?.Invoke(totalSw.Elapsed);
                    enteredAction = true;
                    return action();
                });
        }
        catch (NonRetryableTransferException)
        {
            // 既に構造化分類済みの共通ジャーナル障害または個別安全停止例外はそのまま伝播する
            throw;
        }
        catch (TimeoutException tex) when (!enteredAction)
        {
            // v2.7.26 (N3) / v2.7.27: 排他ロック取得時のタイムアウトのみを構造化共通障害へ統一分類する
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"復旧ジャーナル({JournalPath})の排他ロック取得がタイムアウトしました: {tex.Message}",
                tex,
                journalFailureKind: JournalLoadFailureKind.IoOrPermissionError);
        }
        catch (Exception ex) when (!enteredAction && (ex is IOException or UnauthorizedAccessException))
        {
            // v2.7.26 (N3) / v2.7.27: 排他ロック取得境界（ロックファイル作成・オープン等）の I/O・権限障害のみを分類し、
            // action() 内のコールバックやテストフックが送出した生 IOException は元の型で伝播させる
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"復旧ジャーナル({JournalPath})の排他ロック準備で I/O・権限障害が発生しました: {ex.Message}",
                ex,
                journalFailureKind: JournalLoadFailureKind.IoOrPermissionError);
        }
        finally
        {
            if (totalSw != null)
            {
                totalSw.Stop();
                opObserver?.Invoke(totalSw.Elapsed);
            }
        }
    }

    private static UploadJournalEntry CloneEntry(UploadJournalEntry src) => new()
    {
        Id = src.Id,
        ResourceKey = src.ResourceKey,
        SiteKey = src.SiteKey,
        Host = src.Host,
        Port = src.Port,
        User = src.User,
        RemotePath = src.RemotePath,
        SecondaryRemotePath = src.SecondaryRemotePath,
        RemotePathIsDirectory = src.RemotePathIsDirectory,
        TempRemotePath = src.TempRemotePath,
        OldRemotePath = src.OldRemotePath,
        StagedCurrentMainRemotePath = src.StagedCurrentMainRemotePath,
        StagedCurrentMainHistory = src.StagedCurrentMainHistory != null ? new List<string>(src.StagedCurrentMainHistory) : new List<string>(),
        OriginalSize = src.OriginalSize,
        ExpectedNewSize = src.ExpectedNewSize,
        State = src.State,
        OwnerInstanceId = src.OwnerInstanceId,
        OwnerProcessId = src.OwnerProcessId,
        OwnerProcessStartUtcTicks = src.OwnerProcessStartUtcTicks,
        OwnerSessionId = src.OwnerSessionId,
        OriginJobId = src.OriginJobId ?? "",
        UpdatedAtUtc = src.UpdatedAtUtc,
        Note = src.Note,
        LocalBackupRequirement = src.LocalBackupRequirement,
        LocalBackupPath = src.LocalBackupPath,
        LocalBackupSha256 = src.LocalBackupSha256,
        LocalBackupSize = src.LocalBackupSize,
        LocalBackupSnapshotDir = src.LocalBackupSnapshotDir,
        LocalBackupManifestPath = src.LocalBackupManifestPath,
        LastUnknownCause = src.LastUnknownCause,
        ReverifyAttemptCount = src.ReverifyAttemptCount,
        NextReverifyAfterUtc = src.NextReverifyAfterUtc,
        LastRecoveryMode = src.LastRecoveryMode,
        UserCanceled = src.UserCanceled,
        ManualReviewReasonCode = src.ManualReviewReasonCode,
        PendingStrictApproval = src.PendingStrictApproval,
        PendingStrictApprovalOperation = src.PendingStrictApprovalOperation ?? "",
        PriorStateBeforeManualReview = src.PriorStateBeforeManualReview,
        LastVerifiedServerSummary = src.LastVerifiedServerSummary ?? "",
        ManualReviewBlockingReason = src.ManualReviewBlockingReason ?? "",
        PreservationPhase = src.PreservationPhase,
        PreservationDirectory = src.PreservationDirectory ?? "",
        PreservationManifestPath = src.PreservationManifestPath ?? "",
        PreservationManifestSha256 = src.PreservationManifestSha256 ?? "",
        LinkedPriorPreservationManifestPath = src.LinkedPriorPreservationManifestPath ?? "",
        ExpectedNewSha256 = src.ExpectedNewSha256 ?? "",
        PriorPreservedEntryId = src.PriorPreservedEntryId ?? "",
        RetainedServerAuxiliaryPaths = src.RetainedServerAuxiliaryPaths != null ? new List<string>(src.RetainedServerAuxiliaryPaths) : new List<string>()
    };

    /// <summary>
    /// v2.3.10 (P1-02): 進行中の全候補保全トランザクション（PreservationPending 〜 ReuploadLinked）か判定する共通ガード。
    /// 接続時自動復旧・手動一括復旧・V1/V2 復旧エンジンが進行中保全を迂回・破壊しないよう全経路で参照する。
    /// </summary>
    public static bool IsActivePreservationTransaction(UploadJournalEntry? entry)
        => entry != null &&
           entry.PreservationPhase is PreservationTransactionPhase.PreservationPending
               or PreservationTransactionPhase.PreservationVerified
               or PreservationTransactionPhase.CleanupPending
               or PreservationTransactionPhase.ReuploadPending;

    /// <summary>
    /// v2.3.6 (Auto-Recovery 2.1): ManualReviewRequired への移行時に元の復旧工程 (PriorStateBeforeManualReview) を
    /// 必ず独立保全し、停止理由コードが None のまま放置されることを構造的に防止する共通ヘルパー。
    /// </summary>
    public static void TransitionToManualReview(
        UploadJournalEntry entry,
        ManualReviewReasonCode reasonCode,
        string note,
        string? blockingReason = null)
    {
        if (entry == null) return;
        if (entry.State != UploadJournalState.ManualReviewRequired)
        {
            entry.PriorStateBeforeManualReview = entry.State;
        }
        entry.State = UploadJournalState.ManualReviewRequired;
        entry.ManualReviewReasonCode = reasonCode != ManualReviewReasonCode.None
            ? reasonCode
            : ManualReviewReasonCode.AmbiguousServerState;
        if (!string.IsNullOrWhiteSpace(note))
        {
            entry.Note = note;
        }
        entry.ManualReviewBlockingReason = !string.IsNullOrWhiteSpace(blockingReason)
            ? blockingReason
            : (!string.IsNullOrWhiteSpace(note) ? note : entry.ManualReviewBlockingReason);
    }

    /// <summary>
    /// v2.3.7 (P2-06): 復元完了・後続フェーズ進行時に古い手動確認メタデータをクリアし、
    /// 過去の工程情報が新しい処理へ誤適用されることを防止する。
    /// </summary>
    public static void ClearManualReviewMetadata(UploadJournalEntry entry)
    {
        if (entry == null) return;
        entry.PriorStateBeforeManualReview = null;
        entry.ManualReviewReasonCode = ManualReviewReasonCode.None;
        entry.ManualReviewBlockingReason = "";
        entry.PendingStrictApproval = false;
        entry.PendingStrictApprovalOperation = "";
    }

    public static List<UploadJournalEntry> LoadForResourceStrict(string resourceKey)
    {
        return ExecuteWithLock(() =>
            LoadDocumentStrictUnlocked().Entries
                .Where(e => EntryMatchesResourceKey(e, resourceKey))
                .Select(CloneEntry)
                .ToList());
    }

    public static UploadJournalEntry? FindBlockingEntryForResourcePath(
        string resourceKey,
        string remotePath,
        bool isDirectory = false,
        string? excludeEntryId = null)
    {
        return ExecuteWithLock(() =>
            {
            var found = LoadDocumentStrictUnlocked().Entries.FirstOrDefault(e =>
                EntryMatchesResourceKey(e, resourceKey) &&
                !string.Equals(e.Id, excludeEntryId, StringComparison.Ordinal) &&
                EntryBlocksOperation(e, remotePath, isDirectory));
            return found != null ? CloneEntry(found) : null;
        });
    }

    public static bool TryClaimForRecoveryStrict(string entryId, string sessionId, out UploadJournalEntry? claimed)
        => TryClaimForRecoveryStrict(entryId, sessionId, allowManualReviewReevaluation: false, out claimed);

    /// <summary>
    /// v2.3.0: Auto-Recovery 2.0 用の排他所有権取得。
    /// allowManualReviewReevaluation=true の場合は、過去に ManualReviewRequired とされたエントリも
    /// 他プロセス非稼働 (Dead) を確認のうえ安全再評価対象として原子的にクレームできる。
    /// </summary>
    public static bool TryClaimForRecoveryStrict(
        string entryId,
        string sessionId,
        bool allowManualReviewReevaluation,
        out UploadJournalEntry? claimed)
        => TryClaimForRecoveryStrict(entryId, sessionId, allowManualReviewReevaluation, out claimed, out _);

    public static bool TryClaimForRecoveryStrict(
        string entryId,
        string sessionId,
        bool allowManualReviewReevaluation,
        out UploadJournalEntry? claimed,
        out long claimToken)
    {
        UploadJournalEntry? result = null;
        long issuedToken = 0;
        bool ok = ExecuteWithLock(() =>
        {
            var doc = LoadDocumentStrictUnlocked();
            int idx = doc.Entries.FindIndex(x => string.Equals(x.Id, entryId, StringComparison.Ordinal));
            if (idx < 0) return false;

            var entry = doc.Entries[idx];
            if (!allowManualReviewReevaluation && entry.State == UploadJournalState.ManualReviewRequired) return false;
            if (GetOwnerLiveness(entry) != OwnerLivenessState.Dead) return false;

            EnsureHostFieldsFromStructuredResourceKey(entry);
            entry.ResourceKey = ResolvePersistedCompatibleResourceKey(entry);
            entry.OwnerInstanceId = CurrentInstanceId;
            entry.OwnerProcessId = CurrentProcessId;
            entry.OwnerProcessStartUtcTicks = CurrentProcessStartUtcTicks;
            entry.OwnerSessionId = sessionId;
            entry.UpdatedAtUtc = DateTime.UtcNow.ToString("O");
            var stored = CloneEntry(entry);
            doc.Entries[idx] = stored;
            SaveDocumentStrictUnlocked(doc);
            issuedToken = IssueAndMarkActiveClaimToken(stored.Id);
            result = CloneEntry(stored);
            return true;
        });
        claimed = result;
        claimToken = issuedToken;
        return ok;
    }

    /// <summary>
    /// P2-04: 指定された候補パスが最新ジャーナルエントリの正当な補助候補に所属するかを検証する。
    /// </summary>
    public static bool IsAuxiliaryCandidateOfEntry(UploadJournalEntry entry, string candidateRemotePath)
    {
        if (string.IsNullOrWhiteSpace(candidateRemotePath)) return false;
        if (string.Equals(candidateRemotePath, entry.RemotePath, StringComparison.Ordinal)) return false;

        if (!string.IsNullOrWhiteSpace(entry.OldRemotePath) &&
            string.Equals(entry.OldRemotePath, candidateRemotePath, StringComparison.Ordinal)) return true;
        if (!string.IsNullOrWhiteSpace(entry.TempRemotePath) &&
            string.Equals(entry.TempRemotePath, candidateRemotePath, StringComparison.Ordinal)) return true;
        if (!string.IsNullOrWhiteSpace(entry.StagedCurrentMainRemotePath) &&
            string.Equals(entry.StagedCurrentMainRemotePath, candidateRemotePath, StringComparison.Ordinal)) return true;
        if (entry.StagedCurrentMainHistory != null &&
            entry.StagedCurrentMainHistory.Any(h => !string.IsNullOrWhiteSpace(h) &&
                string.Equals(h, candidateRemotePath, StringComparison.Ordinal))) return true;

        return false;
    }

    /// <summary>
    /// P1-01: 退避カレント(.ftpdxcur)の新しい退避先を設定する前に、既存の StagedCurrentMainRemotePath を
    /// （たとえそれが復元元自身であっても）必ず StagedCurrentMainHistory へ保全し、中断時の管理情報消失を構造的に防止する。
    /// </summary>
    public static void PreserveCurrentStagedBeforeOverwrite(UploadJournalEntry entry, string newStagedCurrentPath)
    {
        entry.StagedCurrentMainHistory ??= new List<string>();
        if (!string.IsNullOrWhiteSpace(entry.StagedCurrentMainRemotePath) &&
            !string.Equals(entry.StagedCurrentMainRemotePath, newStagedCurrentPath, StringComparison.Ordinal) &&
            !entry.StagedCurrentMainHistory.Contains(entry.StagedCurrentMainRemotePath, StringComparer.Ordinal))
        {
            entry.StagedCurrentMainHistory.Add(entry.StagedCurrentMainRemotePath);
        }
        entry.StagedCurrentMainRemotePath = newStagedCurrentPath;
    }

    /// <summary>
    /// P2-04: 所有権取得と同時に、最新ジャーナルのリソース一致・画面取得時点からの未変更(expectedUpdatedAtUtc)・
    /// 操作対象候補の最新所属を原子的に検証する。
    /// </summary>
    public static bool TryClaimForManualResolutionStrict(
        string entryId,
        string sessionId,
        out UploadJournalEntry? claimed,
        out string rejectReason,
        string? expectedResourceKey = null,
        string? expectedUpdatedAtUtc = null,
        IReadOnlyList<string>? requiredAuxiliaryCandidates = null)
        => TryClaimForManualResolutionWithTokenStrict(
            entryId, sessionId, out claimed, out rejectReason, out _,
            expectedResourceKey, expectedUpdatedAtUtc, requiredAuxiliaryCandidates);

    public static bool TryClaimForManualResolutionWithTokenStrict(
        string entryId,
        string sessionId,
        out UploadJournalEntry? claimed,
        out string rejectReason,
        out long claimToken,
        string? expectedResourceKey = null,
        string? expectedUpdatedAtUtc = null,
        IReadOnlyList<string>? requiredAuxiliaryCandidates = null)
    {
        UploadJournalEntry? result = null;
        string reason = "";
        long issuedToken = 0;
        bool ok = ExecuteWithLock(() =>
        {
            var doc = LoadDocumentStrictUnlocked();
            int idx = doc.Entries.FindIndex(x => string.Equals(x.Id, entryId, StringComparison.Ordinal));
            if (idx < 0)
            {
                reason = "対象の復旧エントリは既に解決または削除されています。一覧を再読み込みしてください。";
                return false;
            }

            var entry = doc.Entries[idx];
            if (GetOwnerLiveness(entry) != OwnerLivenessState.Dead)
            {
                reason = "対象エントリは別プロセスにより処理中です。完了後に再確認してください。";
                return false;
            }

            if (!string.IsNullOrWhiteSpace(expectedResourceKey) &&
                !EntryMatchesResourceKey(entry, expectedResourceKey))
            {
                reason = "接続先サーバーが復旧エントリの対象サーバーと一致しません。";
                return false;
            }

            if (!string.IsNullOrWhiteSpace(expectedUpdatedAtUtc) &&
                !string.Equals(entry.UpdatedAtUtc, expectedUpdatedAtUtc, StringComparison.Ordinal))
            {
                reason = "サーバーまたは復旧状態が別プロセスにより変更されました。再度「サーバー状態を確認」を実行してください。";
                return false;
            }

            if (requiredAuxiliaryCandidates != null)
            {
                foreach (string candPath in requiredAuxiliaryCandidates)
                {
                    if (!IsAuxiliaryCandidateOfEntry(entry, candPath))
                    {
                        reason = $"指定された候補ファイル ({candPath}) は最新ジャーナルの復旧候補に存在しません。再度「サーバー状態を確認」を実行してください。";
                        return false;
                    }
                }
            }

            EnsureHostFieldsFromStructuredResourceKey(entry);
            entry.ResourceKey = ResolvePersistedCompatibleResourceKey(entry);
            entry.OwnerInstanceId = CurrentInstanceId;
            entry.OwnerProcessId = CurrentProcessId;
            entry.OwnerProcessStartUtcTicks = CurrentProcessStartUtcTicks;
            entry.OwnerSessionId = sessionId;
            entry.UpdatedAtUtc = DateTime.UtcNow.ToString("O");
            doc.Entries[idx] = entry;
            SaveDocumentStrictUnlocked(doc);
            issuedToken = IssueAndMarkActiveClaimToken(entry.Id);
            result = entry;
            return true;
        });
        claimed = result;
        rejectReason = reason;
        claimToken = issuedToken;
        return ok;
    }

    public static void ReleaseClaimStrict(string entryId)
        => ReleaseClaimStrict(entryId, expectedClaimToken: null);

    public static void ReleaseClaimStrict(string entryId, long? expectedClaimToken)
    {
        if (string.IsNullOrWhiteSpace(entryId)) return;

        long tokenToRelease = expectedClaimToken ?? 0;
        ClaimLifecycleState? trackedState = null;
        lock (LocalClaimSync)
        {
            if (LocalClaimStates.TryGetValue(entryId, out var existing))
            {
                if (tokenToRelease <= 0)
                {
                    tokenToRelease = existing.ActiveToken > 0 ? existing.ActiveToken : existing.LatestIssuedToken;
                }
                // v2.7.37 (J1 / R2): 入口時点で既に新世代へ移行済みの遅延 Release は即座に無害終了する
                if (tokenToRelease > 0 && existing.LatestIssuedToken > tokenToRelease)
                {
                    return;
                }
                existing.InFlightReleaseCount++;
                trackedState = existing;
            }
            else
            {
                var tmp = new ClaimLifecycleState
                {
                    LatestIssuedToken = tokenToRelease,
                    InFlightReleaseCount = 1
                };
                LocalClaimStates[entryId] = tmp;
                trackedState = tmp;
            }
        }

        try
        {
            ExecuteWithLock(() =>
            {
                bool isStaleRelease = false;
                lock (LocalClaimSync)
                {
                    if (tokenToRelease > 0 &&
                        LocalClaimStates.TryGetValue(entryId, out var stNow) &&
                        stNow.LatestIssuedToken > tokenToRelease)
                    {
                        isStaleRelease = true;
                    }
                }

                var doc = LoadDocumentStrictUnlocked();
                bool modified = false;
                if (!isStaleRelease)
                {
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
                            modified = true;
                        }
                    }
                }

                int extraRepaired = RepairPendingClaimReleasesUnlocked(doc, out var repairedKeys, out var obsoleteKeys);
                CommitPendingRepairRemovals(obsoleteKeys);
                if (modified || extraRepaired > 0)
                {
                    SaveDocumentStrictUnlocked(doc);
                    CommitPendingRepairRemovals(repairedKeys);
                }

                if (!isStaleRelease)
                {
                    lock (LocalClaimSync)
                    {
                        if (LocalClaimStates.TryGetValue(entryId, out var stNow))
                        {
                            if (stNow.PendingRepairToken > 0 &&
                                (tokenToRelease <= 0 || stNow.PendingRepairToken <= tokenToRelease))
                            {
                                stNow.PendingRepairToken = 0;
                            }
                            if (tokenToRelease <= 0 || stNow.ActiveToken == tokenToRelease)
                            {
                                stNow.ActiveToken = 0;
                            }
                        }
                    }
                }
                return true;
            });

            OnAfterReleaseUnlockBeforeOuterFinallyForTest?.Invoke();
        }
        catch
        {
            // v2.7.37 (C4): 遅延 catch 前に新世代が取得・完了しても InFlightReleaseCount > 0 により
            // LatestIssuedToken が保持されているため、古い pending が復活することは絶対にない。
            OnBeforeReleaseCatchRecordPendingForTest?.Invoke();
            lock (LocalClaimSync)
            {
                if (LocalClaimStates.TryGetValue(entryId, out var stNow))
                {
                    bool supersededByNewerClaim = tokenToRelease > 0 && stNow.LatestIssuedToken > tokenToRelease;
                    if (!supersededByNewerClaim)
                    {
                        stNow.PendingRepairToken = tokenToRelease > 0 ? tokenToRelease : Math.Max(1L, stNow.LatestIssuedToken);
                    }
                }
            }
            throw;
        }
        finally
        {
            lock (LocalClaimSync)
            {
                if (LocalClaimStates.TryGetValue(entryId, out var stNow))
                {
                    if (tokenToRelease <= 0 || stNow.ActiveToken == tokenToRelease)
                    {
                        stNow.ActiveToken = 0;
                    }
                    if (trackedState != null)
                    {
                        stNow.InFlightReleaseCount = Math.Max(0, stNow.InFlightReleaseCount - 1);
                    }
                    TryRetireClaimStateLocked(entryId, stNow);
                }
            }
        }
    }

    public static void RegisterNewStrict(UploadJournalEntry entry)
        => RegisterNewStrict(entry, out _);

    public static void RegisterNewStrict(UploadJournalEntry entry, out long claimToken)
    {
        long issuedToken = 0;
        ExecuteWithLock(() =>
        {
            var doc = LoadDocumentStrictUnlocked();
            EnsureHostFieldsFromStructuredResourceKey(entry);
            string canonicalResKey = ResolveEntryResourceKey(entry);
            // P1-01 (v0.7.30): 永続保存する ResourceKey には旧版(v0.7.26以前)でも照合できる互換形式を保存し、
            // 新版内部の排他判定は Host/Port/User 由来の canonicalResKey (v2:...) で厳密照合する
            entry.ResourceKey = ResolvePersistedCompatibleResourceKey(entry);
            entry.StagedCurrentMainHistory ??= new List<string>();

            var conflict = doc.Entries.FirstOrDefault(e =>
                EntryMatchesResourceKey(e, canonicalResKey) &&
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
            var stored = CloneEntry(entry);
            doc.Entries.Add(stored);
            if (ReferenceEquals(doc, _cachedDoc))
            {
                if (_cachedEntryIndices != null && !string.IsNullOrEmpty(stored.Id)) _cachedEntryIndices[stored.Id] = doc.Entries.Count - 1;
                if (IsRiskyJournalEntry(stored)) _cachedRiskyEntryCount++;
            }
            if (!TryAppendWalMutationUnlocked(doc, op: "U", stored.Id, stored))
            {
                SaveDocumentStrictUnlocked(doc, forceCompactWal: true);
            }
            issuedToken = IssueAndMarkActiveClaimToken(entry.Id);
            return true;
        });
        claimToken = issuedToken;
    }

    /// <summary>
    /// v2.3.10 (P1-03): テスト用フック（原子的引き継ぎ保存の直前クラッシュを検証するため）。
    /// </summary>
    internal static Action? OnBeforeAtomicPreservedHandoverSaveForTest { get; set; }

    /// <summary>
    /// v2.3.10 (P1-03): ReuploadPending 状態の旧保全ジャーナル (priorPreservedEntryId) を、
    /// 単一のクロスプロセス Mutex および単一の原子的ジャーナル保存トランザクション内で
    /// 新規アップロード用ジャーナル (PreservationPhase=ReuploadLinked) へ直接置換・引き継ぎする。
    /// これにより「旧ジャーナル削除〜新ジャーナル登録」間の強制終了による保全履歴消失ウィンドウを完全に排除する。
    /// </summary>
    public static void RegisterNewReplacingPreservedReuploadStrict(
        UploadJournalEntry newEntry,
        string priorPreservedEntryId,
        string expectedManifestPath,
        string expectedManifestSha256)
        => RegisterNewReplacingPreservedReuploadStrict(newEntry, priorPreservedEntryId, expectedManifestPath, expectedManifestSha256, out _);

    public static void RegisterNewReplacingPreservedReuploadStrict(
        UploadJournalEntry newEntry,
        string priorPreservedEntryId,
        string expectedManifestPath,
        string expectedManifestSha256,
        out long claimToken)
    {
        if (string.IsNullOrWhiteSpace(priorPreservedEntryId))
        {
            RegisterNewStrict(newEntry, out claimToken);
            return;
        }

        long issuedToken = 0;
        ExecuteWithLock(() =>
        {
            var doc = LoadDocumentStrictUnlocked();
            EnsureHostFieldsFromStructuredResourceKey(newEntry);
            string canonicalResKey = ResolveEntryResourceKey(newEntry);
            newEntry.ResourceKey = ResolvePersistedCompatibleResourceKey(newEntry);
            newEntry.StagedCurrentMainHistory ??= new List<string>();

            int priorIdx = doc.Entries.FindIndex(x => string.Equals(x.Id, priorPreservedEntryId, StringComparison.Ordinal));
            if (priorIdx < 0)
            {
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"引き継ぎ元の保全済み復旧エントリ({priorPreservedEntryId})が既に消失または変更されたため安全停止しました: {newEntry.RemotePath}");
            }

            var prior = doc.Entries[priorIdx];
            if (!EntryMatchesResourceKey(prior, canonicalResKey) ||
                !string.Equals(prior.RemotePath, newEntry.RemotePath, StringComparison.Ordinal) ||
                prior.PreservationPhase != PreservationTransactionPhase.ReuploadPending ||
                !string.Equals(prior.PreservationManifestPath, expectedManifestPath, StringComparison.Ordinal) ||
                !string.Equals(prior.PreservationManifestSha256, expectedManifestSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"引き継ぎ元の保全トランザクション整合性が一致しないため安全停止しました (phase={prior.PreservationPhase}): {newEntry.RemotePath}");
            }

            // 引き継ぎ元以外の競合（同一パス二重登録・配下ロック等）を厳格排他検証
            var otherConflict = doc.Entries.FirstOrDefault(e =>
                !string.Equals(e.Id, priorPreservedEntryId, StringComparison.Ordinal) &&
                EntryMatchesResourceKey(e, canonicalResKey) &&
                (EntryBlocksOperation(e, newEntry.RemotePath, newEntry.RemotePathIsDirectory) ||
                 (!string.IsNullOrWhiteSpace(newEntry.SecondaryRemotePath) && EntryBlocksOperation(e, newEntry.SecondaryRemotePath, newEntry.RemotePathIsDirectory))));
            if (otherConflict != null)
            {
                var liveness = GetOwnerLiveness(otherConflict);
                string detail = liveness == OwnerLivenessState.Live
                    ? $"別プロセス(PID:{otherConflict.OwnerProcessId})が同一または配下パスを操作中です"
                    : $"未解決の別復旧保留({otherConflict.State})が存在するため保護停止しました";
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"{detail}: {otherConflict.RemotePath}");
            }

            newEntry.OwnerInstanceId = CurrentInstanceId;
            newEntry.OwnerProcessId = CurrentProcessId;
            newEntry.OwnerProcessStartUtcTicks = CurrentProcessStartUtcTicks;
            newEntry.UpdatedAtUtc = DateTime.UtcNow.ToString("O");
            newEntry.PreservationPhase = PreservationTransactionPhase.ReuploadLinked;
            newEntry.PreservationDirectory = prior.PreservationDirectory ?? "";
            newEntry.PreservationManifestPath = expectedManifestPath ?? "";
            newEntry.PreservationManifestSha256 = expectedManifestSha256 ?? "";
            newEntry.LinkedPriorPreservationManifestPath = expectedManifestPath ?? "";
            newEntry.PriorPreservedEntryId = priorPreservedEntryId;
            newEntry.RetainedServerAuxiliaryPaths = prior.RetainedServerAuxiliaryPaths != null
                ? new List<string>(prior.RetainedServerAuxiliaryPaths)
                : new List<string>();

            OnBeforeAtomicPreservedHandoverSaveForTest?.Invoke();

            var stored = CloneEntry(newEntry);
            doc.Entries[priorIdx] = stored;
            if (ReferenceEquals(doc, _cachedDoc))
            {
                _cachedEntryIndices?.Remove(priorPreservedEntryId);
                if (_cachedEntryIndices != null && !string.IsNullOrEmpty(stored.Id))
                    _cachedEntryIndices[stored.Id] = priorIdx;
                bool wasRisky = IsRiskyJournalEntry(prior);
                bool nowRisky = IsRiskyJournalEntry(stored);
                if (wasRisky != nowRisky) _cachedRiskyEntryCount += nowRisky ? 1 : -1;
            }
            // 原子的置換は必ず WAL バイパスでフル保存・即時永続化する
            SaveDocumentStrictUnlocked(doc, forceCompactWal: true);
            lock (LocalClaimSync)
            {
                if (LocalClaimStates.TryGetValue(priorPreservedEntryId, out var stPrior))
                {
                    stPrior.ActiveToken = 0;
                    stPrior.PendingRepairToken = 0;
                    TryRetireClaimStateLocked(priorPreservedEntryId, stPrior);
                }
            }
            issuedToken = IssueAndMarkActiveClaimToken(newEntry.Id);
            return true;
        });
        claimToken = issuedToken;
    }

    /// <summary>
    /// P1-01 (v0.8.2): 既存のクロスプロセス Mutex 内で「他プロセス・他エントリとの退避先競合確認」と
    /// 「排他予約のみ（SecondaryRemotePath への記録）」を原子的に実行する。
    /// この段階では復旧対象(OldRemotePath)および State(OldStagedPending) は変更しないため、
    /// サーバー存在確認前にプロセスが強制終了しても未確認の退避先候補が自動復元・削除されることはない。
    /// </summary>
    public static bool TryReserveArchiveCandidatePathStrict(
        UploadJournalEntry entry,
        string candidateArchivePath)
    {
        if (entry == null || string.IsNullOrWhiteSpace(entry.Id) || string.IsNullOrWhiteSpace(candidateArchivePath))
        {
            return false;
        }

        return ExecuteWithLock(() =>
        {
            var doc = LoadDocumentStrictUnlocked();
            int idx = doc.Entries.FindIndex(x => string.Equals(x.Id, entry.Id, StringComparison.Ordinal));
            if (idx < 0) return false;

            EnsureHostFieldsFromStructuredResourceKey(entry);
            string canonicalResKey = ResolveEntryResourceKey(entry);

            bool hasConflict = doc.Entries.Any(e =>
                !string.Equals(e.Id, entry.Id, StringComparison.Ordinal) &&
                EntryMatchesResourceKey(e, canonicalResKey) &&
                EntryBlocksOperation(e, candidateArchivePath, opIsDir: false));
            if (hasConflict)
            {
                return false;
            }

            entry.SecondaryRemotePath = candidateArchivePath;
            entry.ResourceKey = ResolvePersistedCompatibleResourceKey(entry);
            entry.StagedCurrentMainHistory ??= new List<string>();
            entry.UpdatedAtUtc = DateTime.UtcNow.ToString("O");
            doc.Entries[idx] = CloneEntry(entry);
            SaveDocumentStrictUnlocked(doc);
            return true;
        });
    }

    /// <summary>
    /// P1-01 (v0.8.2): サーバー上の不存在を確認した予約済み退避先を、同一クロスプロセス Mutex 内で
    /// 排他予約(SecondaryRemotePath)から復旧対象(OldRemotePath + OldStagedPending)へ原子的に昇格する。
    /// </summary>
    public static bool TryCommitReservedOldRemotePathStrict(
        UploadJournalEntry entry,
        string confirmedArchivePath,
        long? updatedOriginalSize = null)
    {
        if (entry == null || string.IsNullOrWhiteSpace(entry.Id) || string.IsNullOrWhiteSpace(confirmedArchivePath))
        {
            return false;
        }

        return ExecuteWithLock(() =>
        {
            var doc = LoadDocumentStrictUnlocked();
            int idx = doc.Entries.FindIndex(x => string.Equals(x.Id, entry.Id, StringComparison.Ordinal));
            if (idx < 0) return false;

            EnsureHostFieldsFromStructuredResourceKey(entry);
            string canonicalResKey = ResolveEntryResourceKey(entry);

            bool hasConflict = doc.Entries.Any(e =>
                !string.Equals(e.Id, entry.Id, StringComparison.Ordinal) &&
                EntryMatchesResourceKey(e, canonicalResKey) &&
                EntryBlocksOperation(e, confirmedArchivePath, opIsDir: false));
            if (hasConflict)
            {
                return false;
            }

            entry.OldRemotePath = confirmedArchivePath;
            entry.SecondaryRemotePath = "";
            entry.State = UploadJournalState.OldStagedPending;
            if (updatedOriginalSize is >= 0)
            {
                entry.OriginalSize = updatedOriginalSize.Value;
            }
            entry.ResourceKey = ResolvePersistedCompatibleResourceKey(entry);
            entry.StagedCurrentMainHistory ??= new List<string>();
            entry.UpdatedAtUtc = DateTime.UtcNow.ToString("O");
            doc.Entries[idx] = CloneEntry(entry);
            // v2.7.26 (N2): サーバー旧ファイル退避 (Rename) 実行前に確定退避先と OldStagedPending を必ずディスク同期保存する
            SaveDocumentStrictUnlocked(doc, forceCompactWal: true, requireDurableFlush: true);
            return true;
        });
    }

    /// <summary>
    /// P1-01 (v0.8.2): サーバー存在確認で衝突・不明となった未確定の排他予約(SecondaryRemotePath)を解放する。
    /// </summary>
    public static void ClearReservedArchiveCandidatePathStrict(UploadJournalEntry entry)
    {
        if (entry == null || string.IsNullOrWhiteSpace(entry.Id)) return;
        ExecuteWithLock(() =>
        {
            var doc = LoadDocumentStrictUnlocked();
            int idx = doc.Entries.FindIndex(x => string.Equals(x.Id, entry.Id, StringComparison.Ordinal));
            if (idx < 0) return true;
            if (string.IsNullOrEmpty(entry.SecondaryRemotePath) && string.IsNullOrEmpty(doc.Entries[idx].SecondaryRemotePath))
            {
                return true;
            }

            entry.SecondaryRemotePath = "";
            entry.ResourceKey = ResolvePersistedCompatibleResourceKey(entry);
            entry.StagedCurrentMainHistory ??= new List<string>();
            entry.UpdatedAtUtc = DateTime.UtcNow.ToString("O");
            doc.Entries[idx] = CloneEntry(entry);
            SaveDocumentStrictUnlocked(doc);
            return true;
        });
    }

    public static void UpsertStrict(UploadJournalEntry entry)
    {
        ExecuteWithLock(() =>
        {
            var doc = LoadDocumentStrictUnlocked();
            EnsureHostFieldsFromStructuredResourceKey(entry);
            entry.ResourceKey = ResolvePersistedCompatibleResourceKey(entry);
            entry.StagedCurrentMainHistory ??= new List<string>();
            entry.UpdatedAtUtc = DateTime.UtcNow.ToString("O");
            var stored = CloneEntry(entry);
            int idx = FindEntryIndexFastUnlocked(doc, stored.Id);
            if (idx >= 0)
            {
                bool wasRisky = IsRiskyJournalEntry(doc.Entries[idx]);
                bool nowRisky = IsRiskyJournalEntry(stored);
                doc.Entries[idx] = stored;
                if (ReferenceEquals(doc, _cachedDoc) && wasRisky != nowRisky)
                {
                    _cachedRiskyEntryCount += nowRisky ? 1 : -1;
                }
            }
            else
            {
                doc.Entries.Add(stored);
                if (ReferenceEquals(doc, _cachedDoc))
                {
                    if (_cachedEntryIndices != null && !string.IsNullOrEmpty(stored.Id)) _cachedEntryIndices[stored.Id] = doc.Entries.Count - 1;
                    if (IsRiskyJournalEntry(stored)) _cachedRiskyEntryCount++;
                }
            }
            if (!TryAppendWalMutationUnlocked(doc, op: "U", stored.Id, stored))
            {
                SaveDocumentStrictUnlocked(doc, forceCompactWal: true);
            }
            return true;
        });
    }

    private static readonly JsonSerializerOptions PreservationCompletionReadOpts = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// v2.3.18 (P2-03): RemoveStrict の最終防御ガード。
    /// preservation_completion.json の存在確認だけでなく JSON を実際に解析し、
    /// PriorPreservedEntryId・LinkedUploadJournalId・RemotePath・ManifestContentSha256・終了状態を厳密照合する。
    /// 空ファイル・破損 JSON・別エントリの終了履歴・マニフェスト不一致はすべて拒否する。
    /// </summary>
    private static bool ValidatePreservationCompletionRecordForRemovalUnlocked(
        UploadJournalEntry target,
        string compPath,
        out string failureReason)
    {
        failureReason = "";
        if (string.IsNullOrWhiteSpace(compPath) || !File.Exists(compPath))
        {
            failureReason = "終了履歴ファイルが存在しません";
            return false;
        }
        try
        {
            string raw = File.ReadAllText(compPath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(raw))
            {
                failureReason = "終了履歴ファイルが空です";
                return false;
            }
            // v2.3.19 (P2-03): 必須 JSON プロパティの明示的な実在・型・SchemaVersion を生 JSON から先に検証し、
            // Outcome 欠落時のデフォルト値 (Completed) 通過や SchemaVersion 不正を構造的に遮断する。
            using (var jdoc = JsonDocument.Parse(raw))
            {
                var rootEl = jdoc.RootElement;
                if (rootEl.ValueKind != JsonValueKind.Object)
                {
                    failureReason = "終了履歴 JSON のルートがオブジェクトではありません";
                    return false;
                }
                if (!rootEl.TryGetProperty("SchemaVersion", out var svEl) || svEl.ValueKind != JsonValueKind.Number || !svEl.TryGetInt32(out int sv) || sv is < 1 or > 2)
                {
                    failureReason = "終了履歴の SchemaVersion が欠落または未対応です";
                    return false;
                }
                if (!rootEl.TryGetProperty("FinalPhase", out var fpEl) || fpEl.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
                {
                    failureReason = "終了履歴に FinalPhase が存在しません";
                    return false;
                }
                if (sv >= 2 && (!rootEl.TryGetProperty("Outcome", out var outEl) || outEl.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)))
                {
                    failureReason = "終了履歴に Outcome が存在しません";
                    return false;
                }
                if (!rootEl.TryGetProperty("PriorPreservedEntryId", out var pIdEl) || pIdEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(pIdEl.GetString()) ||
                    !rootEl.TryGetProperty("LinkedUploadJournalId", out var lIdEl) || lIdEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(lIdEl.GetString()) ||
                    !rootEl.TryGetProperty("RemotePath", out var rpEl) || rpEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(rpEl.GetString()) ||
                    !rootEl.TryGetProperty("ManifestPath", out var mpEl) || mpEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(mpEl.GetString()) ||
                    !rootEl.TryGetProperty("ManifestContentSha256", out var msEl) || msEl.ValueKind != JsonValueKind.String)
                {
                    failureReason = "終了履歴の必須プロパティが欠落または不正です";
                    return false;
                }
            }

            var rec = JsonSerializer.Deserialize<PreservationCompletionRecord>(raw, PreservationCompletionReadOpts);
            if (rec == null)
            {
                failureReason = "終了履歴 JSON を解析できません";
                return false;
            }
            if (rec.SchemaVersion is < 1 or > 2)
            {
                failureReason = $"終了履歴の SchemaVersion が未対応です ({rec.SchemaVersion})";
                return false;
            }
            if (!Enum.IsDefined(typeof(PreservationTransactionPhase), rec.FinalPhase) ||
                rec.FinalPhase != PreservationTransactionPhase.Completed)
            {
                failureReason = $"終了状態が不正です (FinalPhase={rec.FinalPhase})";
                return false;
            }
            if (!Enum.IsDefined(typeof(PreservationFinalOutcome), rec.Outcome))
            {
                failureReason = $"終了種別が不正です (Outcome={rec.Outcome})";
                return false;
            }
            if (!string.Equals(rec.LinkedUploadJournalId, target.Id, StringComparison.Ordinal))
            {
                failureReason = $"新規転送IDが不一致です (記録={rec.LinkedUploadJournalId}, 期待={target.Id})";
                return false;
            }
            string expectedPriorId = !string.IsNullOrWhiteSpace(target.PriorPreservedEntryId)
                ? target.PriorPreservedEntryId
                : target.Id;
            if (!string.Equals(rec.PriorPreservedEntryId, expectedPriorId, StringComparison.Ordinal))
            {
                failureReason = $"元保全IDが不一致です (記録={rec.PriorPreservedEntryId}, 期待={expectedPriorId})";
                return false;
            }
            if (!string.Equals(rec.RemotePath, target.RemotePath, StringComparison.Ordinal))
            {
                failureReason = $"対象パスが不一致です (記録={rec.RemotePath}, 期待={target.RemotePath})";
                return false;
            }
            if (!string.IsNullOrWhiteSpace(target.PreservationManifestSha256) &&
                !string.Equals(rec.ManifestContentSha256, target.PreservationManifestSha256, StringComparison.OrdinalIgnoreCase))
            {
                failureReason = "マニフェスト SHA-256 が不一致です";
                return false;
            }
            string expectedManPath = !string.IsNullOrWhiteSpace(target.LinkedPriorPreservationManifestPath)
                ? target.LinkedPriorPreservationManifestPath
                : target.PreservationManifestPath;
            if (!string.IsNullOrWhiteSpace(expectedManPath) &&
                !string.Equals(rec.ManifestPath, expectedManPath, StringComparison.Ordinal))
            {
                failureReason = "マニフェストパスが不一致です";
                return false;
            }
            // v2.3.19 (P2-03): ジャーナルに記録されている保持済み補助候補パスが終了履歴から欠落していないか厳密照合
            if (target.RetainedServerAuxiliaryPaths is { Count: > 0 })
            {
                var recordedRetained = rec.RetainedServerAuxiliaryPaths != null
                    ? new HashSet<string>(rec.RetainedServerAuxiliaryPaths, StringComparer.Ordinal)
                    : null;
                if (recordedRetained == null ||
                    target.RetainedServerAuxiliaryPaths.Any(p => !string.IsNullOrWhiteSpace(p) && !recordedRetained.Contains(p)))
                {
                    failureReason = "ジャーナルに記録された保持済み補助候補パス (RetainedServerAuxiliaryPaths) が終了履歴に不足しています";
                    return false;
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            failureReason = $"終了履歴 JSON の読み込み・解析エラー: {ex.Message}";
            return false;
        }
    }

    public static void RemoveStrict(string entryId)
    {
        ExecuteWithLock(() =>
        {
            var doc = LoadDocumentStrictUnlocked();
            int removed = 0;
            int fastIdx = FindEntryIndexFastUnlocked(doc, entryId);
            if (fastIdx >= 0)
            {
                var targetForRemoval = doc.Entries[fastIdx];
                bool requiresPreservationCompletionRecord =
                    targetForRemoval.PreservationPhase is PreservationTransactionPhase.PreservationVerified
                        or PreservationTransactionPhase.CleanupPending
                        or PreservationTransactionPhase.ReuploadPending
                        or PreservationTransactionPhase.ReuploadLinked &&
                    !string.IsNullOrWhiteSpace(targetForRemoval.PreservationDirectory) &&
                    (!string.IsNullOrWhiteSpace(targetForRemoval.PreservationManifestPath) ||
                     !string.IsNullOrWhiteSpace(targetForRemoval.LinkedPriorPreservationManifestPath));
                if (requiresPreservationCompletionRecord)
                {
                    string compPath = Path.Combine(targetForRemoval.PreservationDirectory, "preservation_completion.json");
                    if (!ValidatePreservationCompletionRecordForRemovalUnlocked(targetForRemoval, compPath, out string compInvalidReason))
                    {
                        throw new NonRetryableTransferException(
                            SafeUploadOutcome.RecoveryRequired,
                            $"全候補保全トランザクション ({targetForRemoval.PreservationPhase}) の終了履歴 (preservation_completion.json) の整合確認に失敗したため、ジャーナル削除を拒否して保護しました ({compInvalidReason}): {targetForRemoval.RemotePath}");
                    }
                }
                bool wasRisky = IsRiskyJournalEntry(targetForRemoval);
                int lastIdx = doc.Entries.Count - 1;
                if (fastIdx != lastIdx)
                {
                    var moved = doc.Entries[lastIdx];
                    doc.Entries[fastIdx] = moved;
                    if (ReferenceEquals(doc, _cachedDoc) && _cachedEntryIndices != null && !string.IsNullOrEmpty(moved.Id))
                    {
                        _cachedEntryIndices[moved.Id] = fastIdx;
                    }
                }
                doc.Entries.RemoveAt(lastIdx);
                if (ReferenceEquals(doc, _cachedDoc))
                {
                    _cachedEntryIndices?.Remove(entryId);
                    if (wasRisky && _cachedRiskyEntryCount > 0) _cachedRiskyEntryCount--;
                }
                removed = 1;
                if (doc.Entries.Count > 0 && _cachedEntryIndices == null)
                {
                    removed += doc.Entries.RemoveAll(x => string.Equals(x.Id, entryId, StringComparison.Ordinal));
                }
            }
            if (removed > 0)
            {
                if (!TryAppendWalMutationUnlocked(doc, op: "D", entryId, null))
                {
                    SaveDocumentStrictUnlocked(doc, forceCompactWal: true);
                }
            }
            lock (LocalClaimSync)
            {
                if (LocalClaimStates.TryGetValue(entryId, out var stRem))
                {
                    stRem.ActiveToken = 0;
                    stRem.PendingRepairToken = 0;
                    TryRetireClaimStateLocked(entryId, stRem);
                }
            }
            return true;
        });
    }

    internal static string ComputeEntriesSha256<T>(List<T> entries)
    {
        string canonical = JsonSerializer.Serialize(entries, JsonOpts);
        return ComputeSha256Hex(canonical);
    }

    private static string ComputeSha256Hex(string text)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static long? ReadGenerationSidecarStrict()
    {
        if (!PathExistsOrThrowIfInaccessible(GenerationSidecarPath))
        {
            return null;
        }

        string s;
        try
        {
            s = File.ReadAllText(GenerationSidecarPath, Encoding.UTF8).Trim();
        }
        catch (Exception ex)
        {
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"復旧ジャーナル世代ファイル({GenerationSidecarPath})を読み取れません: {ex.Message}",
                ex,
                journalFailureKind: JournalLoadFailureKind.IoOrPermissionError);
        }

        if (!long.TryParse(s, out long g) || g < 1)
        {
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"復旧ジャーナル世代ファイル({GenerationSidecarPath})が破損しています（値: '{s}'）。世代逆行防止のため安全停止しました。",
                journalFailureKind: JournalLoadFailureKind.GenerationMismatch);
        }
        return g;
    }

    private static void WriteGenerationSidecarAtomic(long generation, bool durableFlushToDisk = false)
    {
        string tmpGen = $"{GenerationSidecarPath}.{Guid.NewGuid():N}.ftpdxtmp";
        try
        {
            byte[] genBytes = Encoding.UTF8.GetBytes(generation.ToString(System.Globalization.CultureInfo.InvariantCulture));
            using (var gfs = new FileStream(tmpGen, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                gfs.Write(genBytes, 0, genBytes.Length);
                if (durableFlushToDisk) gfs.Flush(flushToDisk: true);
            }
            File.Move(tmpGen, GenerationSidecarPath, overwrite: true);
        }
        catch (Exception ex)
        {
            TryDeleteLocalTempFile(tmpGen);
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"復旧ジャーナル世代ファイルの更新に失敗しました: {ex.Message}",
                ex,
                journalFailureKind: JournalLoadFailureKind.IoOrPermissionError);
        }
    }

    private static UploadJournalEntry ConvertV2_076ToCurrent(UploadJournalEntryV2_076 old) => new()
    {
        Id = old.Id,
        ResourceKey = old.ResourceKey,
        SiteKey = old.SiteKey,
        Host = old.Host,
        Port = old.Port,
        User = old.User,
        RemotePath = old.RemotePath,
        SecondaryRemotePath = old.SecondaryRemotePath,
        RemotePathIsDirectory = old.RemotePathIsDirectory,
        TempRemotePath = old.TempRemotePath,
        OldRemotePath = old.OldRemotePath,
        StagedCurrentMainRemotePath = "",
        StagedCurrentMainHistory = new List<string>(),
        OriginalSize = old.OriginalSize,
        ExpectedNewSize = old.ExpectedNewSize,
        State = old.State,
        OwnerInstanceId = old.OwnerInstanceId,
        OwnerProcessId = old.OwnerProcessId,
        OwnerProcessStartUtcTicks = old.OwnerProcessStartUtcTicks,
        OwnerSessionId = old.OwnerSessionId,
        UpdatedAtUtc = old.UpdatedAtUtc,
        Note = old.Note,
        LocalBackupRequirement = old.State == UploadJournalState.PathOperationLock
            ? LocalBackupRequirement.NotRequired
            : LocalBackupRequirement.Unknown,
        LocalBackupPath = "",
        LocalBackupSha256 = "",
        LocalBackupSize = -1,
        LocalBackupSnapshotDir = "",
        LocalBackupManifestPath = ""
    };

    private static UploadJournalEntry ConvertV3ToCurrent(UploadJournalEntryV3 old) => new()
    {
        Id = old.Id,
        ResourceKey = old.ResourceKey,
        SiteKey = old.SiteKey,
        Host = old.Host,
        Port = old.Port,
        User = old.User,
        RemotePath = old.RemotePath,
        SecondaryRemotePath = old.SecondaryRemotePath,
        RemotePathIsDirectory = old.RemotePathIsDirectory,
        TempRemotePath = old.TempRemotePath,
        OldRemotePath = old.OldRemotePath,
        StagedCurrentMainRemotePath = old.StagedCurrentMainRemotePath ?? "",
        StagedCurrentMainHistory = old.StagedCurrentMainHistory != null ? new List<string>(old.StagedCurrentMainHistory) : new List<string>(),
        OriginalSize = old.OriginalSize,
        ExpectedNewSize = old.ExpectedNewSize,
        State = old.State,
        OwnerInstanceId = old.OwnerInstanceId,
        OwnerProcessId = old.OwnerProcessId,
        OwnerProcessStartUtcTicks = old.OwnerProcessStartUtcTicks,
        OwnerSessionId = old.OwnerSessionId,
        UpdatedAtUtc = old.UpdatedAtUtc,
        Note = old.Note,
        // P1-01 (v1.2.8 / v1.2.10): SchemaVersion 3 以前は PC 側バックアップ要否を保持しないため、
        // PathOperationLock を除き「不要」と断定せず Unknown として旧版の保全を最優先する。
        LocalBackupRequirement = old.State == UploadJournalState.PathOperationLock
            ? LocalBackupRequirement.NotRequired
            : LocalBackupRequirement.Unknown,
        LocalBackupPath = "",
        LocalBackupSha256 = "",
        LocalBackupSize = -1,
        LocalBackupSnapshotDir = "",
        LocalBackupManifestPath = ""
    };

    private static UploadJournalEntry ConvertV6ToCurrent(UploadJournalEntryV6 old) => new()
    {
        Id = old.Id,
        ResourceKey = old.ResourceKey,
        SiteKey = old.SiteKey,
        Host = old.Host,
        Port = old.Port,
        User = old.User,
        RemotePath = old.RemotePath,
        SecondaryRemotePath = old.SecondaryRemotePath,
        RemotePathIsDirectory = old.RemotePathIsDirectory,
        TempRemotePath = old.TempRemotePath,
        OldRemotePath = old.OldRemotePath,
        StagedCurrentMainRemotePath = old.StagedCurrentMainRemotePath ?? "",
        StagedCurrentMainHistory = old.StagedCurrentMainHistory != null ? new List<string>(old.StagedCurrentMainHistory) : new List<string>(),
        OriginalSize = old.OriginalSize,
        ExpectedNewSize = old.ExpectedNewSize,
        State = old.State,
        OwnerInstanceId = old.OwnerInstanceId,
        OwnerProcessId = old.OwnerProcessId,
        OwnerProcessStartUtcTicks = old.OwnerProcessStartUtcTicks,
        OwnerSessionId = old.OwnerSessionId,
        UpdatedAtUtc = old.UpdatedAtUtc,
        Note = old.Note,
        LocalBackupRequirement = old.LocalBackupRequirement,
        LocalBackupPath = old.LocalBackupPath ?? "",
        LocalBackupSha256 = old.LocalBackupSha256 ?? "",
        LocalBackupSize = old.LocalBackupSize,
        LocalBackupSnapshotDir = old.LocalBackupSnapshotDir ?? "",
        LocalBackupManifestPath = old.LocalBackupManifestPath ?? "",
        LastUnknownCause = UnknownCauseKind.None,
        ReverifyAttemptCount = 0,
        NextReverifyAfterUtc = "",
        LastRecoveryMode = AutoRecoveryMode.Standard,
        UserCanceled = false,
        ManualReviewReasonCode = old.State == UploadJournalState.ManualReviewRequired
            ? ManualReviewReasonCode.UnspecifiedLegacy
            : ManualReviewReasonCode.None,
        PendingStrictApproval = false,
        PendingStrictApprovalOperation = "",
        PriorStateBeforeManualReview = null,
        LastVerifiedServerSummary = "",
        ManualReviewBlockingReason = old.State == UploadJournalState.ManualReviewRequired ? (old.Note ?? "") : ""
    };

    private static UploadJournalEntry ConvertV7ToCurrent(UploadJournalEntryV7 old) => new()
    {
        Id = old.Id,
        ResourceKey = old.ResourceKey,
        SiteKey = old.SiteKey,
        Host = old.Host,
        Port = old.Port,
        User = old.User,
        RemotePath = old.RemotePath,
        SecondaryRemotePath = old.SecondaryRemotePath,
        RemotePathIsDirectory = old.RemotePathIsDirectory,
        TempRemotePath = old.TempRemotePath,
        OldRemotePath = old.OldRemotePath,
        StagedCurrentMainRemotePath = old.StagedCurrentMainRemotePath ?? "",
        StagedCurrentMainHistory = old.StagedCurrentMainHistory != null ? new List<string>(old.StagedCurrentMainHistory) : new List<string>(),
        OriginalSize = old.OriginalSize,
        ExpectedNewSize = old.ExpectedNewSize,
        State = old.State,
        OwnerInstanceId = old.OwnerInstanceId,
        OwnerProcessId = old.OwnerProcessId,
        OwnerProcessStartUtcTicks = old.OwnerProcessStartUtcTicks,
        OwnerSessionId = old.OwnerSessionId,
        UpdatedAtUtc = old.UpdatedAtUtc,
        Note = old.Note,
        LocalBackupRequirement = old.LocalBackupRequirement,
        LocalBackupPath = old.LocalBackupPath ?? "",
        LocalBackupSha256 = old.LocalBackupSha256 ?? "",
        LocalBackupSize = old.LocalBackupSize,
        LocalBackupSnapshotDir = old.LocalBackupSnapshotDir ?? "",
        LocalBackupManifestPath = old.LocalBackupManifestPath ?? "",
        LastUnknownCause = old.LastUnknownCause,
        ReverifyAttemptCount = old.ReverifyAttemptCount,
        NextReverifyAfterUtc = old.NextReverifyAfterUtc ?? "",
        LastRecoveryMode = old.LastRecoveryMode,
        UserCanceled = old.UserCanceled,
        ManualReviewReasonCode = old.ManualReviewReasonCode,
        PendingStrictApproval = old.ManualReviewReasonCode == ManualReviewReasonCode.StrictModeApprovalRequired,
        PendingStrictApprovalOperation = "",
        PriorStateBeforeManualReview = null,
        LastVerifiedServerSummary = "",
        ManualReviewBlockingReason = old.State == UploadJournalState.ManualReviewRequired ? (old.Note ?? "") : ""
    };

    private static UploadJournalEntry ConvertV8ToCurrent(UploadJournalEntryV8 old) => new()
    {
        Id = old.Id,
        ResourceKey = old.ResourceKey,
        SiteKey = old.SiteKey,
        Host = old.Host,
        Port = old.Port,
        User = old.User,
        RemotePath = old.RemotePath,
        SecondaryRemotePath = old.SecondaryRemotePath,
        RemotePathIsDirectory = old.RemotePathIsDirectory,
        TempRemotePath = old.TempRemotePath,
        OldRemotePath = old.OldRemotePath,
        StagedCurrentMainRemotePath = old.StagedCurrentMainRemotePath ?? "",
        StagedCurrentMainHistory = old.StagedCurrentMainHistory != null ? new List<string>(old.StagedCurrentMainHistory) : new List<string>(),
        OriginalSize = old.OriginalSize,
        ExpectedNewSize = old.ExpectedNewSize,
        State = old.State,
        OwnerInstanceId = old.OwnerInstanceId,
        OwnerProcessId = old.OwnerProcessId,
        OwnerProcessStartUtcTicks = old.OwnerProcessStartUtcTicks,
        OwnerSessionId = old.OwnerSessionId,
        UpdatedAtUtc = old.UpdatedAtUtc,
        Note = old.Note,
        LocalBackupRequirement = old.LocalBackupRequirement,
        LocalBackupPath = old.LocalBackupPath ?? "",
        LocalBackupSha256 = old.LocalBackupSha256 ?? "",
        LocalBackupSize = old.LocalBackupSize,
        LocalBackupSnapshotDir = old.LocalBackupSnapshotDir ?? "",
        LocalBackupManifestPath = old.LocalBackupManifestPath ?? "",
        LastUnknownCause = old.LastUnknownCause,
        ReverifyAttemptCount = old.ReverifyAttemptCount,
        NextReverifyAfterUtc = old.NextReverifyAfterUtc ?? "",
        LastRecoveryMode = old.LastRecoveryMode,
        UserCanceled = old.UserCanceled,
        ManualReviewReasonCode = old.ManualReviewReasonCode,
        PendingStrictApproval = old.PendingStrictApproval,
        PendingStrictApprovalOperation = old.PendingStrictApprovalOperation ?? "",
        PriorStateBeforeManualReview = null,
        LastVerifiedServerSummary = "",
        ManualReviewBlockingReason = old.State == UploadJournalState.ManualReviewRequired ? (old.Note ?? "") : ""
    };

    private static UploadJournalEntry ConvertV9ToCurrent(UploadJournalEntryV9 old) => new()
    {
        Id = old.Id,
        ResourceKey = old.ResourceKey,
        SiteKey = old.SiteKey,
        Host = old.Host,
        Port = old.Port,
        User = old.User,
        RemotePath = old.RemotePath,
        SecondaryRemotePath = old.SecondaryRemotePath,
        RemotePathIsDirectory = old.RemotePathIsDirectory,
        TempRemotePath = old.TempRemotePath,
        OldRemotePath = old.OldRemotePath,
        StagedCurrentMainRemotePath = old.StagedCurrentMainRemotePath ?? "",
        StagedCurrentMainHistory = old.StagedCurrentMainHistory != null ? new List<string>(old.StagedCurrentMainHistory) : new List<string>(),
        OriginalSize = old.OriginalSize,
        ExpectedNewSize = old.ExpectedNewSize,
        State = old.State,
        OwnerInstanceId = old.OwnerInstanceId,
        OwnerProcessId = old.OwnerProcessId,
        OwnerProcessStartUtcTicks = old.OwnerProcessStartUtcTicks,
        OwnerSessionId = old.OwnerSessionId,
        UpdatedAtUtc = old.UpdatedAtUtc,
        Note = old.Note,
        LocalBackupRequirement = old.LocalBackupRequirement,
        LocalBackupPath = old.LocalBackupPath ?? "",
        LocalBackupSha256 = old.LocalBackupSha256 ?? "",
        LocalBackupSize = old.LocalBackupSize,
        LocalBackupSnapshotDir = old.LocalBackupSnapshotDir ?? "",
        LocalBackupManifestPath = old.LocalBackupManifestPath ?? "",
        LastUnknownCause = old.LastUnknownCause,
        ReverifyAttemptCount = old.ReverifyAttemptCount,
        NextReverifyAfterUtc = old.NextReverifyAfterUtc ?? "",
        LastRecoveryMode = old.LastRecoveryMode,
        UserCanceled = old.UserCanceled,
        ManualReviewReasonCode = old.ManualReviewReasonCode,
        PendingStrictApproval = old.PendingStrictApproval,
        PendingStrictApprovalOperation = old.PendingStrictApprovalOperation ?? "",
        PriorStateBeforeManualReview = old.PriorStateBeforeManualReview,
        LastVerifiedServerSummary = old.LastVerifiedServerSummary ?? "",
        ManualReviewBlockingReason = old.ManualReviewBlockingReason ?? "",
        PreservationPhase = PreservationTransactionPhase.None,
        PreservationDirectory = "",
        PreservationManifestPath = "",
        PreservationManifestSha256 = "",
        LinkedPriorPreservationManifestPath = ""
    };

    private static UploadJournalEntry ConvertV10ToCurrent(UploadJournalEntryV10 old) => new()
    {
        Id = old.Id,
        ResourceKey = old.ResourceKey,
        SiteKey = old.SiteKey,
        Host = old.Host,
        Port = old.Port,
        User = old.User,
        RemotePath = old.RemotePath,
        SecondaryRemotePath = old.SecondaryRemotePath,
        RemotePathIsDirectory = old.RemotePathIsDirectory,
        TempRemotePath = old.TempRemotePath,
        OldRemotePath = old.OldRemotePath,
        StagedCurrentMainRemotePath = old.StagedCurrentMainRemotePath ?? "",
        StagedCurrentMainHistory = old.StagedCurrentMainHistory != null ? new List<string>(old.StagedCurrentMainHistory) : new List<string>(),
        OriginalSize = old.OriginalSize,
        ExpectedNewSize = old.ExpectedNewSize,
        State = old.State,
        OwnerInstanceId = old.OwnerInstanceId,
        OwnerProcessId = old.OwnerProcessId,
        OwnerProcessStartUtcTicks = old.OwnerProcessStartUtcTicks,
        OwnerSessionId = old.OwnerSessionId,
        UpdatedAtUtc = old.UpdatedAtUtc,
        Note = old.Note,
        LocalBackupRequirement = old.LocalBackupRequirement,
        LocalBackupPath = old.LocalBackupPath ?? "",
        LocalBackupSha256 = old.LocalBackupSha256 ?? "",
        LocalBackupSize = old.LocalBackupSize,
        LocalBackupSnapshotDir = old.LocalBackupSnapshotDir ?? "",
        LocalBackupManifestPath = old.LocalBackupManifestPath ?? "",
        LastUnknownCause = old.LastUnknownCause,
        ReverifyAttemptCount = old.ReverifyAttemptCount,
        NextReverifyAfterUtc = old.NextReverifyAfterUtc ?? "",
        LastRecoveryMode = old.LastRecoveryMode,
        UserCanceled = old.UserCanceled,
        ManualReviewReasonCode = old.ManualReviewReasonCode,
        PendingStrictApproval = old.PendingStrictApproval,
        PendingStrictApprovalOperation = old.PendingStrictApprovalOperation ?? "",
        PriorStateBeforeManualReview = old.PriorStateBeforeManualReview,
        LastVerifiedServerSummary = old.LastVerifiedServerSummary ?? "",
        ManualReviewBlockingReason = old.ManualReviewBlockingReason ?? "",
        PreservationPhase = old.PreservationPhase,
        PreservationDirectory = old.PreservationDirectory ?? "",
        PreservationManifestPath = old.PreservationManifestPath ?? "",
        PreservationManifestSha256 = old.PreservationManifestSha256 ?? "",
        LinkedPriorPreservationManifestPath = old.LinkedPriorPreservationManifestPath ?? "",
        ExpectedNewSha256 = ""
    };

    private static UploadJournalEntry ConvertV11ToCurrent(UploadJournalEntryV11 old) => new()
    {
        Id = old.Id,
        ResourceKey = old.ResourceKey,
        SiteKey = old.SiteKey,
        Host = old.Host,
        Port = old.Port,
        User = old.User,
        RemotePath = old.RemotePath,
        SecondaryRemotePath = old.SecondaryRemotePath,
        RemotePathIsDirectory = old.RemotePathIsDirectory,
        TempRemotePath = old.TempRemotePath,
        OldRemotePath = old.OldRemotePath,
        StagedCurrentMainRemotePath = old.StagedCurrentMainRemotePath ?? "",
        StagedCurrentMainHistory = old.StagedCurrentMainHistory != null ? new List<string>(old.StagedCurrentMainHistory) : new List<string>(),
        OriginalSize = old.OriginalSize,
        ExpectedNewSize = old.ExpectedNewSize,
        State = old.State,
        OwnerInstanceId = old.OwnerInstanceId,
        OwnerProcessId = old.OwnerProcessId,
        OwnerProcessStartUtcTicks = old.OwnerProcessStartUtcTicks,
        OwnerSessionId = old.OwnerSessionId,
        UpdatedAtUtc = old.UpdatedAtUtc,
        Note = old.Note,
        LocalBackupRequirement = old.LocalBackupRequirement,
        LocalBackupPath = old.LocalBackupPath ?? "",
        LocalBackupSha256 = old.LocalBackupSha256 ?? "",
        LocalBackupSize = old.LocalBackupSize,
        LocalBackupSnapshotDir = old.LocalBackupSnapshotDir ?? "",
        LocalBackupManifestPath = old.LocalBackupManifestPath ?? "",
        LastUnknownCause = old.LastUnknownCause,
        ReverifyAttemptCount = old.ReverifyAttemptCount,
        NextReverifyAfterUtc = old.NextReverifyAfterUtc ?? "",
        LastRecoveryMode = old.LastRecoveryMode,
        UserCanceled = old.UserCanceled,
        ManualReviewReasonCode = old.ManualReviewReasonCode,
        PendingStrictApproval = old.PendingStrictApproval,
        PendingStrictApprovalOperation = old.PendingStrictApprovalOperation ?? "",
        PriorStateBeforeManualReview = old.PriorStateBeforeManualReview,
        LastVerifiedServerSummary = old.LastVerifiedServerSummary ?? "",
        ManualReviewBlockingReason = old.ManualReviewBlockingReason ?? "",
        PreservationPhase = old.PreservationPhase,
        PreservationDirectory = old.PreservationDirectory ?? "",
        PreservationManifestPath = old.PreservationManifestPath ?? "",
        PreservationManifestSha256 = old.PreservationManifestSha256 ?? "",
        LinkedPriorPreservationManifestPath = old.LinkedPriorPreservationManifestPath ?? "",
        ExpectedNewSha256 = old.ExpectedNewSha256 ?? "",
        PriorPreservedEntryId = ""
    };

    private static UploadJournalEntry ConvertV12ToCurrent(UploadJournalEntryV12 old) => new()
    {
        Id = old.Id,
        ResourceKey = old.ResourceKey,
        SiteKey = old.SiteKey,
        Host = old.Host,
        Port = old.Port,
        User = old.User,
        RemotePath = old.RemotePath,
        SecondaryRemotePath = old.SecondaryRemotePath,
        RemotePathIsDirectory = old.RemotePathIsDirectory,
        TempRemotePath = old.TempRemotePath,
        OldRemotePath = old.OldRemotePath,
        StagedCurrentMainRemotePath = old.StagedCurrentMainRemotePath ?? "",
        StagedCurrentMainHistory = old.StagedCurrentMainHistory != null ? new List<string>(old.StagedCurrentMainHistory) : new List<string>(),
        OriginalSize = old.OriginalSize,
        ExpectedNewSize = old.ExpectedNewSize,
        State = old.State,
        OwnerInstanceId = old.OwnerInstanceId,
        OwnerProcessId = old.OwnerProcessId,
        OwnerProcessStartUtcTicks = old.OwnerProcessStartUtcTicks,
        OwnerSessionId = old.OwnerSessionId,
        UpdatedAtUtc = old.UpdatedAtUtc,
        Note = old.Note,
        LocalBackupRequirement = old.LocalBackupRequirement,
        LocalBackupPath = old.LocalBackupPath ?? "",
        LocalBackupSha256 = old.LocalBackupSha256 ?? "",
        LocalBackupSize = old.LocalBackupSize,
        LocalBackupSnapshotDir = old.LocalBackupSnapshotDir ?? "",
        LocalBackupManifestPath = old.LocalBackupManifestPath ?? "",
        LastUnknownCause = old.LastUnknownCause,
        ReverifyAttemptCount = old.ReverifyAttemptCount,
        NextReverifyAfterUtc = old.NextReverifyAfterUtc ?? "",
        LastRecoveryMode = old.LastRecoveryMode,
        UserCanceled = old.UserCanceled,
        ManualReviewReasonCode = old.ManualReviewReasonCode,
        PendingStrictApproval = old.PendingStrictApproval,
        PendingStrictApprovalOperation = old.PendingStrictApprovalOperation ?? "",
        PriorStateBeforeManualReview = old.PriorStateBeforeManualReview,
        LastVerifiedServerSummary = old.LastVerifiedServerSummary ?? "",
        ManualReviewBlockingReason = old.ManualReviewBlockingReason ?? "",
        PreservationPhase = old.PreservationPhase,
        PreservationDirectory = old.PreservationDirectory ?? "",
        PreservationManifestPath = old.PreservationManifestPath ?? "",
        PreservationManifestSha256 = old.PreservationManifestSha256 ?? "",
        LinkedPriorPreservationManifestPath = old.LinkedPriorPreservationManifestPath ?? "",
        ExpectedNewSha256 = old.ExpectedNewSha256 ?? "",
        PriorPreservedEntryId = old.PriorPreservedEntryId ?? "",
        RetainedServerAuxiliaryPaths = new List<string>()
    };

    private static UploadJournalEntry ConvertV13Pre278ToCurrent(UploadJournalEntryV13Pre278 old) => new()
    {
        Id = old.Id,
        ResourceKey = old.ResourceKey,
        SiteKey = old.SiteKey,
        Host = old.Host,
        Port = old.Port,
        User = old.User,
        RemotePath = old.RemotePath,
        SecondaryRemotePath = old.SecondaryRemotePath,
        RemotePathIsDirectory = old.RemotePathIsDirectory,
        TempRemotePath = old.TempRemotePath,
        OldRemotePath = old.OldRemotePath,
        StagedCurrentMainRemotePath = old.StagedCurrentMainRemotePath ?? "",
        StagedCurrentMainHistory = old.StagedCurrentMainHistory != null ? new List<string>(old.StagedCurrentMainHistory) : new List<string>(),
        OriginalSize = old.OriginalSize,
        ExpectedNewSize = old.ExpectedNewSize,
        State = old.State,
        OwnerInstanceId = old.OwnerInstanceId,
        OwnerProcessId = old.OwnerProcessId,
        OwnerProcessStartUtcTicks = old.OwnerProcessStartUtcTicks,
        OwnerSessionId = old.OwnerSessionId,
        // v2.7.20: 旧形式 (v2.7.7 以前) に存在しない OriginJobId は不明 ("") のまま維持し、現在ジョブIDを絶対に補完しない
        OriginJobId = "",
        UpdatedAtUtc = old.UpdatedAtUtc,
        Note = old.Note,
        LocalBackupRequirement = old.LocalBackupRequirement,
        LocalBackupPath = old.LocalBackupPath ?? "",
        LocalBackupSha256 = old.LocalBackupSha256 ?? "",
        LocalBackupSize = old.LocalBackupSize,
        LocalBackupSnapshotDir = old.LocalBackupSnapshotDir ?? "",
        LocalBackupManifestPath = old.LocalBackupManifestPath ?? "",
        LastUnknownCause = old.LastUnknownCause,
        ReverifyAttemptCount = old.ReverifyAttemptCount,
        NextReverifyAfterUtc = old.NextReverifyAfterUtc ?? "",
        LastRecoveryMode = old.LastRecoveryMode,
        UserCanceled = old.UserCanceled,
        ManualReviewReasonCode = old.ManualReviewReasonCode,
        PendingStrictApproval = old.PendingStrictApproval,
        PendingStrictApprovalOperation = old.PendingStrictApprovalOperation ?? "",
        PriorStateBeforeManualReview = old.PriorStateBeforeManualReview,
        LastVerifiedServerSummary = old.LastVerifiedServerSummary ?? "",
        ManualReviewBlockingReason = old.ManualReviewBlockingReason ?? "",
        PreservationPhase = old.PreservationPhase,
        PreservationDirectory = old.PreservationDirectory ?? "",
        PreservationManifestPath = old.PreservationManifestPath ?? "",
        PreservationManifestSha256 = old.PreservationManifestSha256 ?? "",
        LinkedPriorPreservationManifestPath = old.LinkedPriorPreservationManifestPath ?? "",
        ExpectedNewSha256 = old.ExpectedNewSha256 ?? "",
        PriorPreservedEntryId = old.PriorPreservedEntryId ?? "",
        RetainedServerAuxiliaryPaths = old.RetainedServerAuxiliaryPaths != null ? new List<string>(old.RetainedServerAuxiliaryPaths) : new List<string>()
    };

    private static UploadJournalEntry ConvertV13WithOriginJobIdToCurrent(UploadJournalEntryV13WithOriginJobId old) => new()
    {
        Id = old.Id,
        ResourceKey = old.ResourceKey,
        SiteKey = old.SiteKey,
        Host = old.Host,
        Port = old.Port,
        User = old.User,
        RemotePath = old.RemotePath,
        SecondaryRemotePath = old.SecondaryRemotePath,
        RemotePathIsDirectory = old.RemotePathIsDirectory,
        TempRemotePath = old.TempRemotePath,
        OldRemotePath = old.OldRemotePath,
        StagedCurrentMainRemotePath = old.StagedCurrentMainRemotePath ?? "",
        StagedCurrentMainHistory = old.StagedCurrentMainHistory != null ? new List<string>(old.StagedCurrentMainHistory) : new List<string>(),
        OriginalSize = old.OriginalSize,
        ExpectedNewSize = old.ExpectedNewSize,
        State = old.State,
        OwnerInstanceId = old.OwnerInstanceId,
        OwnerProcessId = old.OwnerProcessId,
        OwnerProcessStartUtcTicks = old.OwnerProcessStartUtcTicks,
        OwnerSessionId = old.OwnerSessionId,
        OriginJobId = old.OriginJobId ?? "",
        UpdatedAtUtc = old.UpdatedAtUtc,
        Note = old.Note,
        LocalBackupRequirement = old.LocalBackupRequirement,
        LocalBackupPath = old.LocalBackupPath ?? "",
        LocalBackupSha256 = old.LocalBackupSha256 ?? "",
        LocalBackupSize = old.LocalBackupSize,
        LocalBackupSnapshotDir = old.LocalBackupSnapshotDir ?? "",
        LocalBackupManifestPath = old.LocalBackupManifestPath ?? "",
        LastUnknownCause = old.LastUnknownCause,
        ReverifyAttemptCount = old.ReverifyAttemptCount,
        NextReverifyAfterUtc = old.NextReverifyAfterUtc ?? "",
        LastRecoveryMode = old.LastRecoveryMode,
        UserCanceled = old.UserCanceled,
        ManualReviewReasonCode = old.ManualReviewReasonCode,
        PendingStrictApproval = old.PendingStrictApproval,
        PendingStrictApprovalOperation = old.PendingStrictApprovalOperation ?? "",
        PriorStateBeforeManualReview = old.PriorStateBeforeManualReview,
        LastVerifiedServerSummary = old.LastVerifiedServerSummary ?? "",
        ManualReviewBlockingReason = old.ManualReviewBlockingReason ?? "",
        PreservationPhase = old.PreservationPhase,
        PreservationDirectory = old.PreservationDirectory ?? "",
        PreservationManifestPath = old.PreservationManifestPath ?? "",
        PreservationManifestSha256 = old.PreservationManifestSha256 ?? "",
        LinkedPriorPreservationManifestPath = old.LinkedPriorPreservationManifestPath ?? "",
        ExpectedNewSha256 = old.ExpectedNewSha256 ?? "",
        PriorPreservedEntryId = old.PriorPreservedEntryId ?? "",
        RetainedServerAuxiliaryPaths = old.RetainedServerAuxiliaryPaths != null ? new List<string>(old.RetainedServerAuxiliaryPaths) : new List<string>()
    };

    private static UploadJournalEntry ConvertV5ToCurrent(UploadJournalEntryV5 old) => new()
    {
        Id = old.Id,
        ResourceKey = old.ResourceKey,
        SiteKey = old.SiteKey,
        Host = old.Host,
        Port = old.Port,
        User = old.User,
        RemotePath = old.RemotePath,
        SecondaryRemotePath = old.SecondaryRemotePath,
        RemotePathIsDirectory = old.RemotePathIsDirectory,
        TempRemotePath = old.TempRemotePath,
        OldRemotePath = old.OldRemotePath,
        StagedCurrentMainRemotePath = old.StagedCurrentMainRemotePath ?? "",
        StagedCurrentMainHistory = old.StagedCurrentMainHistory != null ? new List<string>(old.StagedCurrentMainHistory) : new List<string>(),
        OriginalSize = old.OriginalSize,
        ExpectedNewSize = old.ExpectedNewSize,
        State = old.State,
        OwnerInstanceId = old.OwnerInstanceId,
        OwnerProcessId = old.OwnerProcessId,
        OwnerProcessStartUtcTicks = old.OwnerProcessStartUtcTicks,
        OwnerSessionId = old.OwnerSessionId,
        UpdatedAtUtc = old.UpdatedAtUtc,
        Note = old.Note,
        // P1-01 (v1.2.10): v1.2.8 (SchemaVersion=5) は v1.2.7 経由の旧 V3 エントリを LocalBackupRequirement.NotRequired へ
        // 移行していたため、V5 の NotRequired を「バックアップ不要」と断定できない。
        // 確実にバックアップ対象外と証明できる PathOperationLock のみ NotRequired、
        // パス＋SHA-256 記録済みの Required のみ Required とし、由来を断定できない未解決アップロードエントリは一律 Unknown として保護する。
        LocalBackupRequirement = old.State == UploadJournalState.PathOperationLock
            ? LocalBackupRequirement.NotRequired
            : (old.LocalBackupRequirement == LocalBackupRequirement.Required &&
               !string.IsNullOrWhiteSpace(old.LocalBackupPath) &&
               !string.IsNullOrWhiteSpace(old.LocalBackupSha256)
                ? LocalBackupRequirement.Required
                : LocalBackupRequirement.Unknown),
        LocalBackupPath = old.LocalBackupPath ?? "",
        LocalBackupSha256 = old.LocalBackupSha256 ?? "",
        LocalBackupSize = old.LocalBackupSize,
        LocalBackupSnapshotDir = "",
        LocalBackupManifestPath = ""
    };

    private static UploadJournalEntry ConvertV4ToCurrent(UploadJournalEntryV4 old) => new()
    {
        Id = old.Id,
        ResourceKey = old.ResourceKey,
        SiteKey = old.SiteKey,
        Host = old.Host,
        Port = old.Port,
        User = old.User,
        RemotePath = old.RemotePath,
        SecondaryRemotePath = old.SecondaryRemotePath,
        RemotePathIsDirectory = old.RemotePathIsDirectory,
        TempRemotePath = old.TempRemotePath,
        OldRemotePath = old.OldRemotePath,
        StagedCurrentMainRemotePath = old.StagedCurrentMainRemotePath ?? "",
        StagedCurrentMainHistory = old.StagedCurrentMainHistory != null ? new List<string>(old.StagedCurrentMainHistory) : new List<string>(),
        OriginalSize = old.OriginalSize,
        ExpectedNewSize = old.ExpectedNewSize,
        State = old.State,
        OwnerInstanceId = old.OwnerInstanceId,
        OwnerProcessId = old.OwnerProcessId,
        OwnerProcessStartUtcTicks = old.OwnerProcessStartUtcTicks,
        OwnerSessionId = old.OwnerSessionId,
        UpdatedAtUtc = old.UpdatedAtUtc,
        Note = old.Note,
        // P1-01 (v1.2.9): v1.2.7 (SchemaVersion=4) は v1.2.6 以前の V3 エントリを LocalBackupRequired=false として
        // 移行していたため、V4 の false を「バックアップ不要 (NotRequired)」と断定できない。
        // 確実にバックアップ対象外と証明できる PathOperationLock のみ NotRequired とし、
        // それ以外の未解決アップロードエントリで Required (パス＋SHA-256 記録済み) と確定できないものはすべて Unknown として旧版を保護する。
        LocalBackupRequirement = old.State == UploadJournalState.PathOperationLock
            ? LocalBackupRequirement.NotRequired
            : (old.LocalBackupRequired &&
               !string.IsNullOrWhiteSpace(old.LocalBackupPath) &&
               !string.IsNullOrWhiteSpace(old.LocalBackupSha256)
                ? LocalBackupRequirement.Required
                : LocalBackupRequirement.Unknown),
        LocalBackupPath = old.LocalBackupPath ?? "",
        LocalBackupSha256 = old.LocalBackupSha256 ?? "",
        LocalBackupSize = old.LocalBackupSize,
        LocalBackupSnapshotDir = "",
        LocalBackupManifestPath = ""
    };

    private static UploadJournalEntry ConvertV2_077ToCurrent(UploadJournalEntryV2_077 old) => new()
    {
        Id = old.Id,
        ResourceKey = old.ResourceKey,
        SiteKey = old.SiteKey,
        Host = old.Host,
        Port = old.Port,
        User = old.User,
        RemotePath = old.RemotePath,
        SecondaryRemotePath = old.SecondaryRemotePath,
        RemotePathIsDirectory = old.RemotePathIsDirectory,
        TempRemotePath = old.TempRemotePath,
        OldRemotePath = old.OldRemotePath,
        StagedCurrentMainRemotePath = old.StagedCurrentMainRemotePath ?? "",
        StagedCurrentMainHistory = new List<string>(),
        OriginalSize = old.OriginalSize,
        ExpectedNewSize = old.ExpectedNewSize,
        State = old.State,
        OwnerInstanceId = old.OwnerInstanceId,
        OwnerProcessId = old.OwnerProcessId,
        OwnerProcessStartUtcTicks = old.OwnerProcessStartUtcTicks,
        OwnerSessionId = old.OwnerSessionId,
        UpdatedAtUtc = old.UpdatedAtUtc,
        Note = old.Note,
        LocalBackupRequirement = old.State == UploadJournalState.PathOperationLock
            ? LocalBackupRequirement.NotRequired
            : LocalBackupRequirement.Unknown,
        LocalBackupPath = "",
        LocalBackupSha256 = "",
        LocalBackupSize = -1,
        LocalBackupSnapshotDir = "",
        LocalBackupManifestPath = ""
    };

    private static string _lastCorruptSnapshotSourceKey = "";
    private static string _lastCorruptSnapshotDestPath = "";

    private static (bool Succeeded, string? BackupPath, string MessageSuffix) TryCreateDiagnosticCorruptCopy(string sourcePath)
    {
        try
        {
            var fi = new FileInfo(sourcePath);
            if (!fi.Exists)
            {
                return (false, null, "退避コピー不可（元ファイルが見つかりません）");
            }
            string srcKey = $"{sourcePath}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
            if (string.Equals(_lastCorruptSnapshotSourceKey, srcKey, StringComparison.Ordinal) &&
                !string.IsNullOrEmpty(_lastCorruptSnapshotDestPath) &&
                File.Exists(_lastCorruptSnapshotDestPath))
            {
                return (true, _lastCorruptSnapshotDestPath, $"退避先: {_lastCorruptSnapshotDestPath}");
            }
            string dest = $"{sourcePath}.corrupt.{DateTime.Now:yyyyMMddHHmmssfff}_{Guid.NewGuid().ToString("N")[..6]}";
            File.Copy(sourcePath, dest, overwrite: false);
            if (File.Exists(dest))
            {
                _lastCorruptSnapshotSourceKey = srcKey;
                _lastCorruptSnapshotDestPath = dest;
                return (true, dest, $"退避先: {dest}");
            }
            return (false, null, "退避コピーの作成を確認できませんでした");
        }
        catch (Exception copyEx)
        {
            return (false, null, $"退避コピーに失敗しました ({copyEx.GetType().Name}: {copyEx.Message})");
        }
    }

    internal sealed record PreMigrationBackupResult(
        bool Succeeded,
        string? BackupDirectory,
        IReadOnlyList<string> PreservedFiles,
        string ErrorDetail = "");

    private static PreMigrationBackupResult PreservePreMigrationBundleStrictUnlocked(int fromSchemaVersion, long generation)
    {
        string backupRoot = Path.Combine(EffectiveDirectory, "migration_backups");
        string migId = $"{DateTime.UtcNow:yyyyMMddHHmmssfff}_{Guid.NewGuid().ToString("N")[..6]}";
        string migDir = Path.Combine(backupRoot, $"v{fromSchemaVersion}_g{generation}_{migId}");
        var preserved = new List<string>(4);
        bool createdMigDir = false;
        try
        {
            if (File.Exists(backupRoot))
            {
                throw new IOException($"移行前保全ディレクトリ({backupRoot})が通常ファイルで占有されているため作成できません。");
            }
            Directory.CreateDirectory(migDir);
            createdMigDir = true;

            foreach (string src in new[] { JournalPath, WalPath, GenerationSidecarPath, BackupJournalPath })
            {
                if (!PathExistsOrThrowIfInaccessible(src))
                {
                    continue;
                }
                long expectedLen = new FileInfo(src).Length;
                string dst = Path.Combine(migDir, Path.GetFileName(src));
                File.Copy(src, dst, overwrite: false);
                var dstFi = new FileInfo(dst);
                if (!dstFi.Exists || dstFi.Length != expectedLen)
                {
                    throw new IOException($"移行前原本コピーのサイズ検証に失敗しました: {Path.GetFileName(src)}");
                }
                preserved.Add(dst);
            }

            return new PreMigrationBackupResult(true, migDir, preserved);
        }
        catch (NonRetryableTransferException)
        {
            if (createdMigDir) { try { Directory.Delete(migDir, recursive: true); } catch { } }
            throw;
        }
        catch (Exception ex)
        {
            if (createdMigDir) { try { Directory.Delete(migDir, recursive: true); } catch { } }
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"旧スキーマ(v{fromSchemaVersion})移行前の原本一式保全に失敗したため、原本を保護して移行を安全保留しました: {ex.Message}",
                ex,
                journalFailureKind: JournalLoadFailureKind.IoOrPermissionError);
        }
    }

    private static JournalParseKind TryParseJournalFile(string path, out UploadJournalDocument doc)
        => TryParseJournalFileDetailed(path, out doc, out _, out _, out _);

    private static JournalParseKind TryParseJournalFileDetailed(
        string path,
        out UploadJournalDocument doc,
        out JournalLoadFailureKind failureKind,
        out string failureDetail,
        out int observedSchemaVersion)
    {
        doc = new UploadJournalDocument();
        failureKind = JournalLoadFailureKind.None;
        failureDetail = "";
        observedSchemaVersion = 0;
        string json;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            json = sr.ReadToEnd();
        }
        catch (Exception ioEx) when (ioEx is IOException or UnauthorizedAccessException)
        {
            failureKind = JournalLoadFailureKind.IoOrPermissionError;
            failureDetail = $"{ioEx.GetType().Name}: {ioEx.Message}";
            return JournalParseKind.IoError;
        }
        catch (Exception ex)
        {
            failureKind = JournalLoadFailureKind.IoOrPermissionError;
            failureDetail = $"{ex.GetType().Name}: {ex.Message}";
            return JournalParseKind.IoError;
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            failureKind = JournalLoadFailureKind.JsonSyntaxError;
            failureDetail = "ジャーナルファイルが空です。";
            return JournalParseKind.Invalid;
        }

        try
        {
            using var jdoc = JsonDocument.Parse(json);
            var root = jdoc.RootElement;

            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("SchemaVersion", out var verProp))
            {
                if (verProp.ValueKind != JsonValueKind.Number)
                {
                    failureKind = JournalLoadFailureKind.InvalidSchemaStructureOrEnum;
                    failureDetail = "SchemaVersion が数値ではありません。";
                    return JournalParseKind.Invalid;
                }
                int schemaVer = verProp.GetInt32();
                observedSchemaVersion = schemaVer;

                if (schemaVer > UploadJournalDocument.CurrentSchemaVersion)
                {
                    failureKind = JournalLoadFailureKind.UnsupportedFutureSchema;
                    string writerVer = root.TryGetProperty("WrittenByAppVersion", out var wp) && wp.ValueKind == JsonValueKind.String
                        ? (wp.GetString() ?? "")
                        : "";
                    string writerSuffix = string.IsNullOrWhiteSpace(writerVer) ? "" : $" / 作成アプリ版={writerVer}";
                    failureDetail = $"未対応の新しい保存形式 (SchemaVersion={schemaVer}{writerSuffix}) です。対応バージョンへ更新してください（現行対応上限={UploadJournalDocument.CurrentSchemaVersion}）。";
                    return JournalParseKind.UnsupportedFutureSchema;
                }

                if (!root.TryGetProperty("Generation", out var genProp) || genProp.ValueKind != JsonValueKind.Number)
                {
                    failureKind = JournalLoadFailureKind.InvalidSchemaStructureOrEnum;
                    failureDetail = "Generation フィールドが欠落または不正です。";
                    return JournalParseKind.Invalid;
                }
                long gen = genProp.GetInt64();
                if (gen < 1)
                {
                    failureKind = JournalLoadFailureKind.InvalidSchemaStructureOrEnum;
                    failureDetail = $"Generation 値({gen})が不正です。";
                    return JournalParseKind.Invalid;
                }

                if (!root.TryGetProperty("EntriesSha256", out var hashProp) || hashProp.ValueKind != JsonValueKind.String)
                {
                    failureKind = JournalLoadFailureKind.InvalidSchemaStructureOrEnum;
                    failureDetail = "EntriesSha256 フィールドが欠落または不正です。";
                    return JournalParseKind.Invalid;
                }
                string storedHash = hashProp.GetString() ?? "";
                if (string.IsNullOrWhiteSpace(storedHash))
                {
                    failureKind = JournalLoadFailureKind.InvalidSchemaStructureOrEnum;
                    failureDetail = "EntriesSha256 が空です。";
                    return JournalParseKind.Invalid;
                }

                if (!root.TryGetProperty("Entries", out var entriesElem) || entriesElem.ValueKind != JsonValueKind.Array)
                {
                    failureKind = JournalLoadFailureKind.InvalidSchemaStructureOrEnum;
                    failureDetail = "Entries 配列が欠落または不正です。";
                    return JournalParseKind.Invalid;
                }

                string entriesRaw = entriesElem.GetRawText();

                // SchemaVersion 14 (現行 v2.7.20+)
                if (schemaVer == UploadJournalDocument.CurrentSchemaVersion)
                {
                    var parsedEntries = JsonSerializer.Deserialize<List<UploadJournalEntry>>(entriesRaw, JsonOpts);
                    if (parsedEntries == null) return JournalParseKind.Invalid;

                    foreach (var e in parsedEntries)
                    {
                        if (e == null ||
                            !Enum.IsDefined(typeof(UploadJournalState), e.State) ||
                            !Enum.IsDefined(typeof(LocalBackupRequirement), e.LocalBackupRequirement))
                            return JournalParseKind.Invalid;
                        e.StagedCurrentMainHistory ??= new List<string>();
                        e.LocalBackupPath ??= "";
                        e.LocalBackupSha256 ??= "";
                        e.LocalBackupSnapshotDir ??= "";
                        e.LocalBackupManifestPath ??= "";
                        e.NextReverifyAfterUtc ??= "";
                        e.PendingStrictApprovalOperation ??= "";
                        e.LastVerifiedServerSummary ??= "";
                        e.ManualReviewBlockingReason ??= "";
                        e.PreservationDirectory ??= "";
                        e.PreservationManifestPath ??= "";
                        e.PreservationManifestSha256 ??= "";
                        e.LinkedPriorPreservationManifestPath ??= "";
                        e.ExpectedNewSha256 ??= "";
                        e.PriorPreservedEntryId ??= "";
                        e.OriginJobId ??= "";
                        e.RetainedServerAuxiliaryPaths ??= new List<string>();
                        if (!Enum.IsDefined(typeof(UnknownCauseKind), e.LastUnknownCause))
                            return JournalParseKind.Invalid;
                        if (!Enum.IsDefined(typeof(AutoRecoveryMode), e.LastRecoveryMode))
                            return JournalParseKind.Invalid;
                        if (!Enum.IsDefined(typeof(ManualReviewReasonCode), e.ManualReviewReasonCode))
                            return JournalParseKind.Invalid;
                        if (e.PriorStateBeforeManualReview.HasValue && !Enum.IsDefined(typeof(UploadJournalState), e.PriorStateBeforeManualReview.Value))
                            return JournalParseKind.Invalid;
                        if (!Enum.IsDefined(typeof(PreservationTransactionPhase), e.PreservationPhase))
                            return JournalParseKind.Invalid;
                    }

                    string expectedHash = ComputeEntriesSha256(parsedEntries);
                    if (!string.Equals(storedHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                    {
                        failureKind = JournalLoadFailureKind.IntegrityHashMismatch;
                        failureDetail = $"SchemaVersion={schemaVer} の EntriesSha256 が一致しません。";
                        return JournalParseKind.Invalid;
                    }

                    // P1-01: 空の ResourceKey 補完に加え、v0.9.0 の旧形式 S3/WebDAV エントリを検出した場合は
                    // SHA-256 検証成功後にバケット名／ベースパスを各パスへ展開した新形式へ自動移行する
                    bool migratedLegacyMultiProtocol = false;
                    foreach (var e in parsedEntries)
                    {
                        if (string.IsNullOrWhiteSpace(e.ResourceKey))
                        {
                            e.ResourceKey = ResolvePersistedCompatibleResourceKey(e);
                        }
                        else if (MigrateLegacyV090MultiProtocolEntryInPlace(e))
                        {
                            migratedLegacyMultiProtocol = true;
                        }
                    }
                    doc = new UploadJournalDocument
                    {
                        SchemaVersion = UploadJournalDocument.CurrentSchemaVersion,
                        Generation = gen,
                        UpdatedAtUtc = migratedLegacyMultiProtocol
                            ? DateTime.UtcNow.ToString("O")
                            : (root.TryGetProperty("UpdatedAtUtc", out var up) && up.ValueKind == JsonValueKind.String ? (up.GetString() ?? "") : ""),
                        EntriesSha256 = migratedLegacyMultiProtocol ? ComputeEntriesSha256(parsedEntries) : storedHash,
                        Entries = parsedEntries
                    };
                    return migratedLegacyMultiProtocol ? JournalParseKind.OlderVersionedSchema : JournalParseKind.CurrentSchema;
                }

                // v2.7.20: SchemaVersion 13 の出荷済み 2 形式（v2.7.7 以前 47 プロパティ／v2.7.8〜v2.7.19 48 プロパティ）を
                // それぞれの固定 DTO で厳密 SHA-256 検証＋未反映 WAL 再生し、SchemaVersion 14 へ無損失移行する。
                if (schemaVer == 13)
                {
                    bool? primaryHadOriginJobId = null;
                    int entryElemCount = entriesElem.GetArrayLength();
                    if (entryElemCount > 0)
                    {
                        int withCount = 0;
                        int withoutCount = 0;
                        foreach (var elem in entriesElem.EnumerateArray())
                        {
                            if (elem.ValueKind != JsonValueKind.Object)
                            {
                                failureKind = JournalLoadFailureKind.InvalidSchemaStructureOrEnum;
                                failureDetail = "SchemaVersion=13 の Entries 内にオブジェクト以外の要素があります。";
                                return JournalParseKind.Invalid;
                            }
                            if (elem.TryGetProperty("OriginJobId", out _)) withCount++;
                            else withoutCount++;
                        }
                        if (withCount > 0 && withoutCount > 0)
                        {
                            failureKind = JournalLoadFailureKind.InvalidSchemaStructureOrEnum;
                            failureDetail = "SchemaVersion=13 の Entries 内に OriginJobId 有無の形式混在が検出されました。";
                            return JournalParseKind.Invalid;
                        }
                        primaryHadOriginJobId = withCount > 0;
                    }

                    List<UploadJournalEntry> migratedV13;
                    if (entryElemCount == 0)
                    {
                        string hEmpty = ComputeEntriesSha256(new List<UploadJournalEntryV13Pre278>());
                        if (!string.Equals(storedHash, hEmpty, StringComparison.OrdinalIgnoreCase))
                        {
                            failureKind = JournalLoadFailureKind.IntegrityHashMismatch;
                            failureDetail = "SchemaVersion=13（空配列）の EntriesSha256 が一致しません。";
                            return JournalParseKind.Invalid;
                        }
                        migratedV13 = new List<UploadJournalEntry>();
                    }
                    else if (primaryHadOriginJobId == false)
                    {
                        var v13PreEntries = JsonSerializer.Deserialize<List<UploadJournalEntryV13Pre278>>(entriesRaw, JsonOpts);
                        if (v13PreEntries == null || !v13PreEntries.All(e =>
                                e != null &&
                                Enum.IsDefined(typeof(UploadJournalState), e.State) &&
                                Enum.IsDefined(typeof(LocalBackupRequirement), e.LocalBackupRequirement) &&
                                Enum.IsDefined(typeof(UnknownCauseKind), e.LastUnknownCause) &&
                                Enum.IsDefined(typeof(AutoRecoveryMode), e.LastRecoveryMode) &&
                                Enum.IsDefined(typeof(ManualReviewReasonCode), e.ManualReviewReasonCode) &&
                                (!e.PriorStateBeforeManualReview.HasValue || Enum.IsDefined(typeof(UploadJournalState), e.PriorStateBeforeManualReview.Value)) &&
                                Enum.IsDefined(typeof(PreservationTransactionPhase), e.PreservationPhase)))
                        {
                            failureKind = JournalLoadFailureKind.InvalidSchemaStructureOrEnum;
                            failureDetail = "SchemaVersion=13（v2.7.7 以前形式）に不正な列挙値または構造が含まれています。";
                            return JournalParseKind.Invalid;
                        }
                        foreach (var e13 in v13PreEntries)
                        {
                            e13.StagedCurrentMainHistory ??= new List<string>();
                            e13.LocalBackupPath ??= "";
                            e13.LocalBackupSha256 ??= "";
                            e13.LocalBackupSnapshotDir ??= "";
                            e13.LocalBackupManifestPath ??= "";
                            e13.NextReverifyAfterUtc ??= "";
                            e13.PendingStrictApprovalOperation ??= "";
                            e13.LastVerifiedServerSummary ??= "";
                            e13.ManualReviewBlockingReason ??= "";
                            e13.PreservationDirectory ??= "";
                            e13.PreservationManifestPath ??= "";
                            e13.PreservationManifestSha256 ??= "";
                            e13.LinkedPriorPreservationManifestPath ??= "";
                            e13.ExpectedNewSha256 ??= "";
                            e13.PriorPreservedEntryId ??= "";
                            e13.RetainedServerAuxiliaryPaths ??= new List<string>();
                        }
                        string hPre = ComputeEntriesSha256(v13PreEntries);
                        if (!string.Equals(storedHash, hPre, StringComparison.OrdinalIgnoreCase))
                        {
                            failureKind = JournalLoadFailureKind.IntegrityHashMismatch;
                            failureDetail = "SchemaVersion=13（v2.7.7 以前形式）の EntriesSha256 が一致しません。";
                            return JournalParseKind.Invalid;
                        }
                        migratedV13 = v13PreEntries.Select(ConvertV13Pre278ToCurrent).ToList();
                    }
                    else
                    {
                        var v13PostEntries = JsonSerializer.Deserialize<List<UploadJournalEntryV13WithOriginJobId>>(entriesRaw, JsonOpts);
                        if (v13PostEntries == null || !v13PostEntries.All(e =>
                                e != null &&
                                Enum.IsDefined(typeof(UploadJournalState), e.State) &&
                                Enum.IsDefined(typeof(LocalBackupRequirement), e.LocalBackupRequirement) &&
                                Enum.IsDefined(typeof(UnknownCauseKind), e.LastUnknownCause) &&
                                Enum.IsDefined(typeof(AutoRecoveryMode), e.LastRecoveryMode) &&
                                Enum.IsDefined(typeof(ManualReviewReasonCode), e.ManualReviewReasonCode) &&
                                (!e.PriorStateBeforeManualReview.HasValue || Enum.IsDefined(typeof(UploadJournalState), e.PriorStateBeforeManualReview.Value)) &&
                                Enum.IsDefined(typeof(PreservationTransactionPhase), e.PreservationPhase)))
                        {
                            failureKind = JournalLoadFailureKind.InvalidSchemaStructureOrEnum;
                            failureDetail = "SchemaVersion=13（v2.7.8+ 形式）に不正な列挙値または構造が含まれています。";
                            return JournalParseKind.Invalid;
                        }
                        foreach (var e13 in v13PostEntries)
                        {
                            e13.OriginJobId ??= "";
                            e13.StagedCurrentMainHistory ??= new List<string>();
                            e13.LocalBackupPath ??= "";
                            e13.LocalBackupSha256 ??= "";
                            e13.LocalBackupSnapshotDir ??= "";
                            e13.LocalBackupManifestPath ??= "";
                            e13.NextReverifyAfterUtc ??= "";
                            e13.PendingStrictApprovalOperation ??= "";
                            e13.LastVerifiedServerSummary ??= "";
                            e13.ManualReviewBlockingReason ??= "";
                            e13.PreservationDirectory ??= "";
                            e13.PreservationManifestPath ??= "";
                            e13.PreservationManifestSha256 ??= "";
                            e13.LinkedPriorPreservationManifestPath ??= "";
                            e13.ExpectedNewSha256 ??= "";
                            e13.PriorPreservedEntryId ??= "";
                            e13.RetainedServerAuxiliaryPaths ??= new List<string>();
                        }
                        string hPost = ComputeEntriesSha256(v13PostEntries);
                        if (!string.Equals(storedHash, hPost, StringComparison.OrdinalIgnoreCase))
                        {
                            failureKind = JournalLoadFailureKind.IntegrityHashMismatch;
                            failureDetail = "SchemaVersion=13（v2.7.8+ 形式）の EntriesSha256 が一致しません。";
                            return JournalParseKind.Invalid;
                        }
                        migratedV13 = v13PostEntries.Select(ConvertV13WithOriginJobIdToCurrent).ToList();
                    }

                    // 未反映 WAL を実保存形式（47 プロパティまたは 48 プロパティ、または D レコード）で厳格検証・再生
                    ApplyLegacyV13WalBeforeMigrationStrictUnlocked(migratedV13, gen, primaryHadOriginJobId);
                    foreach (var e in migratedV13)
                    {
                        if (string.IsNullOrWhiteSpace(e.ResourceKey))
                        {
                            EnsureHostFieldsFromStructuredResourceKey(e);
                            e.ResourceKey = ResolvePersistedCompatibleResourceKey(e);
                        }
                        else
                        {
                            MigrateLegacyV090MultiProtocolEntryInPlace(e);
                        }
                    }
                    doc = new UploadJournalDocument
                    {
                        SchemaVersion = UploadJournalDocument.CurrentSchemaVersion,
                        WrittenByAppVersion = AutoRecovery3SessionDiagnostics.CurrentAppVersion,
                        Generation = gen,
                        UpdatedAtUtc = DateTime.UtcNow.ToString("O"),
                        EntriesSha256 = ComputeEntriesSha256(migratedV13),
                        Entries = migratedV13
                    };
                    return JournalParseKind.OlderVersionedSchema;
                }

                // v2.3.12 (P1-02 / P2-02): SchemaVersion 12 (v2.3.11) の正確な旧モデル SHA-256 検証＋未反映 WAL 再生＆無損失移行
                if (schemaVer == 12)
                {
                    var v12Entries = JsonSerializer.Deserialize<List<UploadJournalEntryV12>>(entriesRaw, JsonOpts);
                    if (v12Entries != null && v12Entries.All(e =>
                            e != null &&
                            Enum.IsDefined(typeof(UploadJournalState), e.State) &&
                            Enum.IsDefined(typeof(LocalBackupRequirement), e.LocalBackupRequirement) &&
                            Enum.IsDefined(typeof(UnknownCauseKind), e.LastUnknownCause) &&
                            Enum.IsDefined(typeof(AutoRecoveryMode), e.LastRecoveryMode) &&
                            Enum.IsDefined(typeof(ManualReviewReasonCode), e.ManualReviewReasonCode) &&
                            (!e.PriorStateBeforeManualReview.HasValue || Enum.IsDefined(typeof(UploadJournalState), e.PriorStateBeforeManualReview.Value)) &&
                            Enum.IsDefined(typeof(PreservationTransactionPhase), e.PreservationPhase)))
                    {
                        foreach (var e12 in v12Entries)
                        {
                            e12.StagedCurrentMainHistory ??= new List<string>();
                            e12.LocalBackupPath ??= "";
                            e12.LocalBackupSha256 ??= "";
                            e12.LocalBackupSnapshotDir ??= "";
                            e12.LocalBackupManifestPath ??= "";
                            e12.NextReverifyAfterUtc ??= "";
                            e12.PendingStrictApprovalOperation ??= "";
                            e12.LastVerifiedServerSummary ??= "";
                            e12.ManualReviewBlockingReason ??= "";
                            e12.PreservationDirectory ??= "";
                            e12.PreservationManifestPath ??= "";
                            e12.PreservationManifestSha256 ??= "";
                            e12.LinkedPriorPreservationManifestPath ??= "";
                            e12.ExpectedNewSha256 ??= "";
                            e12.PriorPreservedEntryId ??= "";
                        }
                        string hV12 = ComputeEntriesSha256(v12Entries);
                        if (string.Equals(storedHash, hV12, StringComparison.OrdinalIgnoreCase))
                        {
                            ApplyLegacyV12WalBeforeMigrationStrictUnlocked(v12Entries, gen);
                            var migrated = v12Entries.Select(ConvertV12ToCurrent).ToList();
                            foreach (var e in migrated)
                            {
                                if (string.IsNullOrWhiteSpace(e.ResourceKey))
                                {
                                    EnsureHostFieldsFromStructuredResourceKey(e);
                                    e.ResourceKey = ResolvePersistedCompatibleResourceKey(e);
                                }
                                else
                                {
                                    MigrateLegacyV090MultiProtocolEntryInPlace(e);
                                }
                            }
                            doc = new UploadJournalDocument
                            {
                                SchemaVersion = UploadJournalDocument.CurrentSchemaVersion,
                                Generation = gen,
                                UpdatedAtUtc = DateTime.UtcNow.ToString("O"),
                                EntriesSha256 = ComputeEntriesSha256(migrated),
                                Entries = migrated
                            };
                            return JournalParseKind.OlderVersionedSchema;
                        }
                    }
                    return JournalParseKind.Invalid;
                }

                // v2.3.11 (P2-02): SchemaVersion 11 (v2.3.10) の正確な旧モデル SHA-256 検証＋未反映 WAL 再生＆無損失移行
                if (schemaVer == 11)
                {
                    var v11Entries = JsonSerializer.Deserialize<List<UploadJournalEntryV11>>(entriesRaw, JsonOpts);
                    if (v11Entries != null && v11Entries.All(e =>
                            e != null &&
                            Enum.IsDefined(typeof(UploadJournalState), e.State) &&
                            Enum.IsDefined(typeof(LocalBackupRequirement), e.LocalBackupRequirement) &&
                            Enum.IsDefined(typeof(UnknownCauseKind), e.LastUnknownCause) &&
                            Enum.IsDefined(typeof(AutoRecoveryMode), e.LastRecoveryMode) &&
                            Enum.IsDefined(typeof(ManualReviewReasonCode), e.ManualReviewReasonCode) &&
                            (!e.PriorStateBeforeManualReview.HasValue || Enum.IsDefined(typeof(UploadJournalState), e.PriorStateBeforeManualReview.Value)) &&
                            Enum.IsDefined(typeof(PreservationTransactionPhase), e.PreservationPhase)))
                    {
                        foreach (var e11 in v11Entries)
                        {
                            e11.StagedCurrentMainHistory ??= new List<string>();
                            e11.LocalBackupPath ??= "";
                            e11.LocalBackupSha256 ??= "";
                            e11.LocalBackupSnapshotDir ??= "";
                            e11.LocalBackupManifestPath ??= "";
                            e11.NextReverifyAfterUtc ??= "";
                            e11.PendingStrictApprovalOperation ??= "";
                            e11.LastVerifiedServerSummary ??= "";
                            e11.ManualReviewBlockingReason ??= "";
                            e11.PreservationDirectory ??= "";
                            e11.PreservationManifestPath ??= "";
                            e11.PreservationManifestSha256 ??= "";
                            e11.LinkedPriorPreservationManifestPath ??= "";
                            e11.ExpectedNewSha256 ??= "";
                        }
                        string hV11 = ComputeEntriesSha256(v11Entries);
                        if (string.Equals(storedHash, hV11, StringComparison.OrdinalIgnoreCase))
                        {
                            ApplyLegacyV11WalBeforeMigrationStrictUnlocked(v11Entries, gen);
                            var migrated = v11Entries.Select(ConvertV11ToCurrent).ToList();
                            foreach (var e in migrated)
                            {
                                if (string.IsNullOrWhiteSpace(e.ResourceKey))
                                {
                                    EnsureHostFieldsFromStructuredResourceKey(e);
                                    e.ResourceKey = ResolvePersistedCompatibleResourceKey(e);
                                }
                                else
                                {
                                    MigrateLegacyV090MultiProtocolEntryInPlace(e);
                                }
                            }
                            doc = new UploadJournalDocument
                            {
                                SchemaVersion = UploadJournalDocument.CurrentSchemaVersion,
                                Generation = gen,
                                UpdatedAtUtc = DateTime.UtcNow.ToString("O"),
                                EntriesSha256 = ComputeEntriesSha256(migrated),
                                Entries = migrated
                            };
                            return JournalParseKind.OlderVersionedSchema;
                        }
                    }
                    return JournalParseKind.Invalid;
                }

                // v2.3.10 (P2-02): SchemaVersion 10 (v2.3.9) の正確な旧モデル SHA-256 検証＋未反映 WAL 再生＆無損失移行
                if (schemaVer == 10)
                {
                    var v10Entries = JsonSerializer.Deserialize<List<UploadJournalEntryV10>>(entriesRaw, JsonOpts);
                    if (v10Entries != null && v10Entries.All(e =>
                            e != null &&
                            Enum.IsDefined(typeof(UploadJournalState), e.State) &&
                            Enum.IsDefined(typeof(LocalBackupRequirement), e.LocalBackupRequirement) &&
                            Enum.IsDefined(typeof(UnknownCauseKind), e.LastUnknownCause) &&
                            Enum.IsDefined(typeof(AutoRecoveryMode), e.LastRecoveryMode) &&
                            Enum.IsDefined(typeof(ManualReviewReasonCode), e.ManualReviewReasonCode) &&
                            (!e.PriorStateBeforeManualReview.HasValue || Enum.IsDefined(typeof(UploadJournalState), e.PriorStateBeforeManualReview.Value)) &&
                            Enum.IsDefined(typeof(PreservationTransactionPhase), e.PreservationPhase)))
                    {
                        foreach (var e10 in v10Entries)
                        {
                            e10.StagedCurrentMainHistory ??= new List<string>();
                            e10.LocalBackupPath ??= "";
                            e10.LocalBackupSha256 ??= "";
                            e10.LocalBackupSnapshotDir ??= "";
                            e10.LocalBackupManifestPath ??= "";
                            e10.NextReverifyAfterUtc ??= "";
                            e10.PendingStrictApprovalOperation ??= "";
                            e10.LastVerifiedServerSummary ??= "";
                            e10.ManualReviewBlockingReason ??= "";
                            e10.PreservationDirectory ??= "";
                            e10.PreservationManifestPath ??= "";
                            e10.PreservationManifestSha256 ??= "";
                            e10.LinkedPriorPreservationManifestPath ??= "";
                        }
                        string hV10 = ComputeEntriesSha256(v10Entries);
                        if (string.Equals(storedHash, hV10, StringComparison.OrdinalIgnoreCase))
                        {
                            ApplyLegacyV10WalBeforeMigrationStrictUnlocked(v10Entries, gen);
                            var migrated = v10Entries.Select(ConvertV10ToCurrent).ToList();
                            foreach (var e in migrated)
                            {
                                if (string.IsNullOrWhiteSpace(e.ResourceKey))
                                {
                                    EnsureHostFieldsFromStructuredResourceKey(e);
                                    e.ResourceKey = ResolvePersistedCompatibleResourceKey(e);
                                }
                                else
                                {
                                    MigrateLegacyV090MultiProtocolEntryInPlace(e);
                                }
                            }
                            doc = new UploadJournalDocument
                            {
                                SchemaVersion = UploadJournalDocument.CurrentSchemaVersion,
                                Generation = gen,
                                UpdatedAtUtc = DateTime.UtcNow.ToString("O"),
                                EntriesSha256 = ComputeEntriesSha256(migrated),
                                Entries = migrated
                            };
                            return JournalParseKind.OlderVersionedSchema;
                        }
                    }
                    return JournalParseKind.Invalid;
                }

                // v2.3.9 (P1-04): SchemaVersion 9 (v2.3.6〜v2.3.8) の正確な旧モデル SHA-256 検証＋未反映 WAL 再生＆無損失移行
                if (schemaVer == 9)
                {
                    var v9Entries = JsonSerializer.Deserialize<List<UploadJournalEntryV9>>(entriesRaw, JsonOpts);
                    if (v9Entries != null && v9Entries.All(e =>
                            e != null &&
                            Enum.IsDefined(typeof(UploadJournalState), e.State) &&
                            Enum.IsDefined(typeof(LocalBackupRequirement), e.LocalBackupRequirement) &&
                            Enum.IsDefined(typeof(UnknownCauseKind), e.LastUnknownCause) &&
                            Enum.IsDefined(typeof(AutoRecoveryMode), e.LastRecoveryMode) &&
                            Enum.IsDefined(typeof(ManualReviewReasonCode), e.ManualReviewReasonCode) &&
                            (!e.PriorStateBeforeManualReview.HasValue || Enum.IsDefined(typeof(UploadJournalState), e.PriorStateBeforeManualReview.Value))))
                    {
                        foreach (var e9 in v9Entries)
                        {
                            e9.StagedCurrentMainHistory ??= new List<string>();
                            e9.LocalBackupPath ??= "";
                            e9.LocalBackupSha256 ??= "";
                            e9.LocalBackupSnapshotDir ??= "";
                            e9.LocalBackupManifestPath ??= "";
                            e9.NextReverifyAfterUtc ??= "";
                            e9.PendingStrictApprovalOperation ??= "";
                            e9.LastVerifiedServerSummary ??= "";
                            e9.ManualReviewBlockingReason ??= "";
                        }
                        string hV9 = ComputeEntriesSha256(v9Entries);
                        if (string.Equals(storedHash, hV9, StringComparison.OrdinalIgnoreCase))
                        {
                            ApplyLegacyV9WalBeforeMigrationStrictUnlocked(v9Entries, gen);
                            var migrated = v9Entries.Select(ConvertV9ToCurrent).ToList();
                            foreach (var e in migrated)
                            {
                                if (string.IsNullOrWhiteSpace(e.ResourceKey))
                                {
                                    EnsureHostFieldsFromStructuredResourceKey(e);
                                    e.ResourceKey = ResolvePersistedCompatibleResourceKey(e);
                                }
                                else
                                {
                                    MigrateLegacyV090MultiProtocolEntryInPlace(e);
                                }
                            }
                            doc = new UploadJournalDocument
                            {
                                SchemaVersion = UploadJournalDocument.CurrentSchemaVersion,
                                Generation = gen,
                                UpdatedAtUtc = DateTime.UtcNow.ToString("O"),
                                EntriesSha256 = ComputeEntriesSha256(migrated),
                                Entries = migrated
                            };
                            return JournalParseKind.OlderVersionedSchema;
                        }
                    }
                    return JournalParseKind.Invalid;
                }

                // v2.3.6: SchemaVersion 8 (v2.3.3〜v2.3.5) の正確な旧モデル SHA-256 検証＋未反映 WAL 再生＆無損失移行
                if (schemaVer == 8)
                {
                    var v8Entries = JsonSerializer.Deserialize<List<UploadJournalEntryV8>>(entriesRaw, JsonOpts);
                    if (v8Entries != null && v8Entries.All(e =>
                            e != null &&
                            Enum.IsDefined(typeof(UploadJournalState), e.State) &&
                            Enum.IsDefined(typeof(LocalBackupRequirement), e.LocalBackupRequirement) &&
                            Enum.IsDefined(typeof(UnknownCauseKind), e.LastUnknownCause) &&
                            Enum.IsDefined(typeof(AutoRecoveryMode), e.LastRecoveryMode) &&
                            Enum.IsDefined(typeof(ManualReviewReasonCode), e.ManualReviewReasonCode)))
                    {
                        foreach (var e8 in v8Entries)
                        {
                            e8.StagedCurrentMainHistory ??= new List<string>();
                            e8.LocalBackupPath ??= "";
                            e8.LocalBackupSha256 ??= "";
                            e8.LocalBackupSnapshotDir ??= "";
                            e8.LocalBackupManifestPath ??= "";
                            e8.NextReverifyAfterUtc ??= "";
                            e8.PendingStrictApprovalOperation ??= "";
                        }
                        string hV8 = ComputeEntriesSha256(v8Entries);
                        if (string.Equals(storedHash, hV8, StringComparison.OrdinalIgnoreCase))
                        {
                            ApplyLegacyV8WalBeforeMigrationStrictUnlocked(v8Entries, gen);
                            var migrated = v8Entries.Select(ConvertV8ToCurrent).ToList();
                            foreach (var e in migrated)
                            {
                                if (string.IsNullOrWhiteSpace(e.ResourceKey))
                                {
                                    EnsureHostFieldsFromStructuredResourceKey(e);
                                    e.ResourceKey = ResolvePersistedCompatibleResourceKey(e);
                                }
                                else
                                {
                                    MigrateLegacyV090MultiProtocolEntryInPlace(e);
                                }
                            }
                            doc = new UploadJournalDocument
                            {
                                SchemaVersion = UploadJournalDocument.CurrentSchemaVersion,
                                Generation = gen,
                                UpdatedAtUtc = DateTime.UtcNow.ToString("O"),
                                EntriesSha256 = ComputeEntriesSha256(migrated),
                                Entries = migrated
                            };
                            return JournalParseKind.OlderVersionedSchema;
                        }
                    }
                    return JournalParseKind.Invalid;
                }

                // v2.3.3 (P2-03): SchemaVersion 7 (v2.3.0〜v2.3.2) の正確な旧モデル SHA-256 検証＋未反映 WAL 再生＆無損失移行
                if (schemaVer == 7)
                {
                    var v7Entries = JsonSerializer.Deserialize<List<UploadJournalEntryV7>>(entriesRaw, JsonOpts);
                    if (v7Entries != null && v7Entries.All(e =>
                            e != null &&
                            Enum.IsDefined(typeof(UploadJournalState), e.State) &&
                            Enum.IsDefined(typeof(LocalBackupRequirement), e.LocalBackupRequirement) &&
                            Enum.IsDefined(typeof(UnknownCauseKind), e.LastUnknownCause) &&
                            Enum.IsDefined(typeof(AutoRecoveryMode), e.LastRecoveryMode) &&
                            Enum.IsDefined(typeof(ManualReviewReasonCode), e.ManualReviewReasonCode)))
                    {
                        foreach (var e7 in v7Entries)
                        {
                            e7.StagedCurrentMainHistory ??= new List<string>();
                            e7.LocalBackupPath ??= "";
                            e7.LocalBackupSha256 ??= "";
                            e7.LocalBackupSnapshotDir ??= "";
                            e7.LocalBackupManifestPath ??= "";
                            e7.NextReverifyAfterUtc ??= "";
                        }
                        string hV7 = ComputeEntriesSha256(v7Entries);
                        if (string.Equals(storedHash, hV7, StringComparison.OrdinalIgnoreCase))
                        {
                            ApplyLegacyV7WalBeforeMigrationStrictUnlocked(v7Entries, gen);
                            var migrated = v7Entries.Select(ConvertV7ToCurrent).ToList();
                            foreach (var e in migrated)
                            {
                                if (string.IsNullOrWhiteSpace(e.ResourceKey))
                                {
                                    EnsureHostFieldsFromStructuredResourceKey(e);
                                    e.ResourceKey = ResolvePersistedCompatibleResourceKey(e);
                                }
                                else
                                {
                                    MigrateLegacyV090MultiProtocolEntryInPlace(e);
                                }
                            }
                            doc = new UploadJournalDocument
                            {
                                SchemaVersion = UploadJournalDocument.CurrentSchemaVersion,
                                Generation = gen,
                                UpdatedAtUtc = DateTime.UtcNow.ToString("O"),
                                EntriesSha256 = ComputeEntriesSha256(migrated),
                                Entries = migrated
                            };
                            return JournalParseKind.OlderVersionedSchema;
                        }
                    }
                    return JournalParseKind.Invalid;
                }

                // v2.3.0: SchemaVersion 6 (v1.2.10〜v2.2.0) の正確な旧モデル SHA-256 検証＆無損失移行
                if (schemaVer == 6)
                {
                    var v6Entries = JsonSerializer.Deserialize<List<UploadJournalEntryV6>>(entriesRaw, JsonOpts);
                    if (v6Entries != null && v6Entries.All(e =>
                            e != null &&
                            Enum.IsDefined(typeof(UploadJournalState), e.State) &&
                            Enum.IsDefined(typeof(LocalBackupRequirement), e.LocalBackupRequirement)))
                    {
                        foreach (var e6 in v6Entries)
                        {
                            e6.StagedCurrentMainHistory ??= new List<string>();
                            e6.LocalBackupPath ??= "";
                            e6.LocalBackupSha256 ??= "";
                            e6.LocalBackupSnapshotDir ??= "";
                            e6.LocalBackupManifestPath ??= "";
                        }
                        string hV6 = ComputeEntriesSha256(v6Entries);
                        if (string.Equals(storedHash, hV6, StringComparison.OrdinalIgnoreCase))
                        {
                            // v2.3.1 (P1-03): SchemaVersion=6 -> 7 移行時、未反映の旧版 WAL (recovery_journal.wal) が
                            // 存在すれば必ずハッシュチェーン検証・再生してから SchemaVersion=7 へ変換・永続保存する。
                            // WAL が破損・改ざん・世代不整合の場合は安全停止し、旧 WAL を無検証で削除しない。
                            ApplyLegacyV6WalBeforeMigrationStrictUnlocked(v6Entries, gen);
                            var migrated = v6Entries.Select(ConvertV6ToCurrent).ToList();
                            foreach (var e in migrated)
                            {
                                if (string.IsNullOrWhiteSpace(e.ResourceKey))
                                {
                                    EnsureHostFieldsFromStructuredResourceKey(e);
                                    e.ResourceKey = ResolvePersistedCompatibleResourceKey(e);
                                }
                                else
                                {
                                    MigrateLegacyV090MultiProtocolEntryInPlace(e);
                                }
                            }
                            doc = new UploadJournalDocument
                            {
                                SchemaVersion = UploadJournalDocument.CurrentSchemaVersion,
                                Generation = gen,
                                UpdatedAtUtc = DateTime.UtcNow.ToString("O"),
                                EntriesSha256 = ComputeEntriesSha256(migrated),
                                Entries = migrated
                            };
                            return JournalParseKind.OlderVersionedSchema;
                        }
                    }
                    return JournalParseKind.Invalid;
                }

                // P1-01 (v1.2.10): SchemaVersion 5 (v1.2.8 / v1.2.9) の正確な旧モデル SHA-256 検証＆無損失保守移行
                if (schemaVer == 5)
                {
                    var v5Entries = JsonSerializer.Deserialize<List<UploadJournalEntryV5>>(entriesRaw, JsonOpts);
                    if (v5Entries != null && v5Entries.All(e =>
                            e != null &&
                            Enum.IsDefined(typeof(UploadJournalState), e.State) &&
                            Enum.IsDefined(typeof(LocalBackupRequirement), e.LocalBackupRequirement)))
                    {
                        foreach (var e5 in v5Entries) e5.StagedCurrentMainHistory ??= new List<string>();
                        string hV5 = ComputeEntriesSha256(v5Entries);
                        if (string.Equals(storedHash, hV5, StringComparison.OrdinalIgnoreCase))
                        {
                            var migrated = v5Entries.Select(ConvertV5ToCurrent).ToList();
                            foreach (var e in migrated)
                            {
                                if (string.IsNullOrWhiteSpace(e.ResourceKey))
                                {
                                    EnsureHostFieldsFromStructuredResourceKey(e);
                                    e.ResourceKey = ResolvePersistedCompatibleResourceKey(e);
                                }
                                else
                                {
                                    MigrateLegacyV090MultiProtocolEntryInPlace(e);
                                }
                            }
                            doc = new UploadJournalDocument
                            {
                                SchemaVersion = UploadJournalDocument.CurrentSchemaVersion,
                                Generation = gen,
                                UpdatedAtUtc = DateTime.UtcNow.ToString("O"),
                                EntriesSha256 = ComputeEntriesSha256(migrated),
                                Entries = migrated
                            };
                            return JournalParseKind.OlderVersionedSchema;
                        }
                    }
                    return JournalParseKind.Invalid;
                }

                // P1-01 (v1.2.8 / v1.2.9): SchemaVersion 4 (v1.2.7) の正確な旧モデル SHA-256 検証＆無損失保守移行
                if (schemaVer == 4)
                {
                    var v4Entries = JsonSerializer.Deserialize<List<UploadJournalEntryV4>>(entriesRaw, JsonOpts);
                    if (v4Entries != null && v4Entries.All(e => e != null && Enum.IsDefined(typeof(UploadJournalState), e.State)))
                    {
                        foreach (var e4 in v4Entries) e4.StagedCurrentMainHistory ??= new List<string>();
                        string hV4 = ComputeEntriesSha256(v4Entries);
                        if (string.Equals(storedHash, hV4, StringComparison.OrdinalIgnoreCase))
                        {
                            var migrated = v4Entries.Select(ConvertV4ToCurrent).ToList();
                            foreach (var e in migrated)
                            {
                                if (string.IsNullOrWhiteSpace(e.ResourceKey))
                                {
                                    EnsureHostFieldsFromStructuredResourceKey(e);
                                    e.ResourceKey = ResolvePersistedCompatibleResourceKey(e);
                                }
                                else
                                {
                                    MigrateLegacyV090MultiProtocolEntryInPlace(e);
                                }
                            }
                            doc = new UploadJournalDocument
                            {
                                SchemaVersion = UploadJournalDocument.CurrentSchemaVersion,
                                Generation = gen,
                                UpdatedAtUtc = DateTime.UtcNow.ToString("O"),
                                EntriesSha256 = ComputeEntriesSha256(migrated),
                                Entries = migrated
                            };
                            return JournalParseKind.OlderVersionedSchema;
                        }
                    }
                    return JournalParseKind.Invalid;
                }

                // P1-01 (v1.2.7 / v1.2.8): SchemaVersion 3 (v0.7.8〜v1.2.6) の正確な旧モデル SHA-256 検証＆無損失移行
                if (schemaVer == 3)
                {
                    var v3Entries = JsonSerializer.Deserialize<List<UploadJournalEntryV3>>(entriesRaw, JsonOpts);
                    if (v3Entries != null && v3Entries.All(e => e != null && Enum.IsDefined(typeof(UploadJournalState), e.State)))
                    {
                        foreach (var e3 in v3Entries) e3.StagedCurrentMainHistory ??= new List<string>();
                        string hV3 = ComputeEntriesSha256(v3Entries);
                        if (string.Equals(storedHash, hV3, StringComparison.OrdinalIgnoreCase))
                        {
                            var migrated = v3Entries.Select(ConvertV3ToCurrent).ToList();
                            foreach (var e in migrated)
                            {
                                if (string.IsNullOrWhiteSpace(e.ResourceKey))
                                {
                                    EnsureHostFieldsFromStructuredResourceKey(e);
                                    e.ResourceKey = ResolvePersistedCompatibleResourceKey(e);
                                }
                                else
                                {
                                    MigrateLegacyV090MultiProtocolEntryInPlace(e);
                                }
                            }
                            doc = new UploadJournalDocument
                            {
                                SchemaVersion = UploadJournalDocument.CurrentSchemaVersion,
                                Generation = gen,
                                UpdatedAtUtc = DateTime.UtcNow.ToString("O"),
                                EntriesSha256 = ComputeEntriesSha256(migrated),
                                Entries = migrated
                            };
                            return JournalParseKind.OlderVersionedSchema;
                        }
                    }
                    return JournalParseKind.Invalid;
                }

                // P1-01: SchemaVersion 2 (v0.7.6 および v0.7.7) の正確な旧モデル別 SHA-256 検証＆無損失移行
                if (schemaVer == 2)
                {
                    // まず v0.7.6 固定モデルで検証
                    var v2_076 = JsonSerializer.Deserialize<List<UploadJournalEntryV2_076>>(entriesRaw, JsonOpts);
                    if (v2_076 != null && v2_076.All(e => e != null && Enum.IsDefined(typeof(UploadJournalState), e.State)))
                    {
                        string h076 = ComputeEntriesSha256(v2_076);
                        if (string.Equals(storedHash, h076, StringComparison.OrdinalIgnoreCase))
                        {
                            var migrated = v2_076.Select(ConvertV2_076ToCurrent).ToList();
                            foreach (var e in migrated) { EnsureHostFieldsFromStructuredResourceKey(e); e.ResourceKey = ResolvePersistedCompatibleResourceKey(e); }
                            doc = new UploadJournalDocument
                            {
                                SchemaVersion = UploadJournalDocument.CurrentSchemaVersion,
                                Generation = gen,
                                UpdatedAtUtc = DateTime.UtcNow.ToString("O"),
                                EntriesSha256 = ComputeEntriesSha256(migrated),
                                Entries = migrated
                            };
                            return JournalParseKind.OlderVersionedSchema;
                        }
                    }

                    // 次に v0.7.7 固定モデルで検証
                    var v2_077 = JsonSerializer.Deserialize<List<UploadJournalEntryV2_077>>(entriesRaw, JsonOpts);
                    if (v2_077 != null && v2_077.All(e => e != null && Enum.IsDefined(typeof(UploadJournalState), e.State)))
                    {
                        string h077 = ComputeEntriesSha256(v2_077);
                        if (string.Equals(storedHash, h077, StringComparison.OrdinalIgnoreCase))
                        {
                            var migrated = v2_077.Select(ConvertV2_077ToCurrent).ToList();
                            foreach (var e in migrated) { EnsureHostFieldsFromStructuredResourceKey(e); e.ResourceKey = ResolvePersistedCompatibleResourceKey(e); }
                            doc = new UploadJournalDocument
                            {
                                SchemaVersion = UploadJournalDocument.CurrentSchemaVersion,
                                Generation = gen,
                                UpdatedAtUtc = DateTime.UtcNow.ToString("O"),
                                EntriesSha256 = ComputeEntriesSha256(migrated),
                                Entries = migrated
                            };
                            return JournalParseKind.OlderVersionedSchema;
                        }
                    }

                    return JournalParseKind.Invalid;
                }

                return JournalParseKind.Invalid;
            }

            // レガシー未バージョン配列形式（v0.7.4 / v0.7.5）
            if (root.ValueKind == JsonValueKind.Array)
            {
                var migrated = new List<UploadJournalEntry>();
                foreach (var elem in root.EnumerateArray())
                {
                    if (elem.ValueKind != JsonValueKind.Object) return JournalParseKind.Invalid;

                    bool hasOwnerFields =
                        (elem.TryGetProperty("OwnerProcessId", out var opid) && opid.ValueKind == JsonValueKind.Number && opid.GetInt32() > 0) ||
                        (elem.TryGetProperty("OwnerInstanceId", out var oiid) && oiid.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(oiid.GetString()));
                    bool stateIsNumeric = elem.TryGetProperty("State", out var stProp) && stProp.ValueKind == JsonValueKind.Number;

                    var entry = JsonSerializer.Deserialize<UploadJournalEntry>(elem.GetRawText(), JsonOpts);
                    if (entry == null) return JournalParseKind.Invalid;
                    EnsureHostFieldsFromStructuredResourceKey(entry); entry.ResourceKey = ResolvePersistedCompatibleResourceKey(entry);
                    entry.StagedCurrentMainHistory ??= new List<string>();
                    entry.LocalBackupRequirement = LocalBackupRequirement.Unknown;

                    if (hasOwnerFields && stateIsNumeric)
                    {
                        TransitionToManualReview(entry, ManualReviewReasonCode.UnspecifiedLegacy, entry.Note);
                        entry.Note = $"[v0.7.5 移行保護] 旧数値状態({stProp.GetInt32()})の自動解釈を避けるため手動確認待ちへ保護しました。";
                    }
                    else if (!Enum.IsDefined(typeof(UploadJournalState), entry.State))
                    {
                        TransitionToManualReview(entry, ManualReviewReasonCode.UnspecifiedLegacy, entry.Note);
                        entry.Note = "[旧版移行保護] 未知の状態値を検出したため手動確認待ちへ保護しました。";
                    }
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
                return JournalParseKind.LegacyUnversionedArray;
            }

            failureKind = JournalLoadFailureKind.InvalidSchemaStructureOrEnum;
            failureDetail = "認識できないジャーナル JSON 形式です。";
            return JournalParseKind.Invalid;
        }
        catch (NonRetryableTransferException)
        {
            // WAL 検証・移行で発生した構造化安全停止例外は握り潰さずそのまま上位へ伝播する
            throw;
        }
        catch (JsonException jex)
        {
            failureKind = JournalLoadFailureKind.JsonSyntaxError;
            failureDetail = $"JSON 構文エラー (Line={jex.LineNumber}, Pos={jex.BytePositionInLine}): {jex.Message}";
            return JournalParseKind.Invalid;
        }
        catch (Exception ex)
        {
            failureKind = JournalLoadFailureKind.InvalidSchemaStructureOrEnum;
            failureDetail = $"{ex.GetType().Name}: {ex.Message}";
            return JournalParseKind.Invalid;
        }
    }

    private static UploadJournalDocument LoadDocumentStrictUnlocked()
    {
        string jp = JournalPath;
        if (_activeBatchScopeDepth > 0 &&
            _cachedDoc != null &&
            string.Equals(_cachedDocPath, jp, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var fi = new FileInfo(jp);
                if (fi.Exists && fi.Length == _cachedDocLength && fi.LastWriteTimeUtc.Ticks == _cachedDocWriteTicks)
                {
                    var gfi = new FileInfo(GenerationSidecarPath);
                    bool gExists = gfi.Exists;
                    if (gExists == _cachedGenExists &&
                        (!gExists || (gfi.Length == _cachedGenLength && gfi.LastWriteTimeUtc.Ticks == _cachedGenWriteTicks)))
                    {
                        var wfi = new FileInfo(WalPath);
                        bool wExists = wfi.Exists;
                        if (wExists == _cachedWalExists &&
                            (!wExists || (wfi.Length == _cachedWalLength && wfi.LastWriteTimeUtc.Ticks == _cachedWalWriteTicks)))
                        {
                            return _cachedDoc;
                        }
                    }
                }
            }
            catch { }
            InvalidateBatchCacheUnlocked();
        }

        bool primaryExists = PathExistsOrThrowIfInaccessible(jp);
        bool bakExists = PathExistsOrThrowIfInaccessible(BackupJournalPath);
        long? expectedMinGen = ReadGenerationSidecarStrict();

        if (!primaryExists)
        {
            if (bakExists || expectedMinGen.HasValue)
            {
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"メインの復旧ジャーナル({JournalPath})が欠落していますが、過去世代の痕跡が検出されました。古い世代での誤上書きを防ぐため操作を中止しました。",
                    journalFailureKind: JournalLoadFailureKind.MissingPrimaryWithHistoryTrace);
            }
            return new UploadJournalDocument { Generation = 0 };
        }

        var parseKind = TryParseJournalFileDetailed(JournalPath, out var primaryDoc, out var parseFailureKind, out var parseFailureDetail, out int observedSchemaVer);
        if (parseKind == JournalParseKind.CurrentSchema)
        {
            if (expectedMinGen.HasValue)
            {
                if (primaryDoc.Generation < expectedMinGen.Value)
                {
                    throw new NonRetryableTransferException(
                        SafeUploadOutcome.RecoveryRequired,
                        $"復旧ジャーナルの世代番号({primaryDoc.Generation})が最新記録({expectedMinGen.Value})より古いため、不整合を検知して安全停止しました。",
                        journalFailureKind: JournalLoadFailureKind.GenerationMismatch);
                }
                if (primaryDoc.Generation > expectedMinGen.Value)
                {
                    WriteGenerationSidecarAtomic(primaryDoc.Generation);
                }
            }
            else
            {
                WriteGenerationSidecarAtomic(primaryDoc.Generation);
            }
            ApplyWalIfPresentStrictUnlocked(primaryDoc);
            return primaryDoc;
        }

        if (parseKind == JournalParseKind.OlderVersionedSchema)
        {
            if (expectedMinGen.HasValue && primaryDoc.Generation < expectedMinGen.Value)
            {
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ復旧ジャーナルの世代番号({primaryDoc.Generation})が最新記録({expectedMinGen.Value})より古いため、巻き戻りを検知して安全停止しました。",
                    journalFailureKind: JournalLoadFailureKind.GenerationMismatch);
            }
            _ = PreservePreMigrationBundleStrictUnlocked(observedSchemaVer, primaryDoc.Generation);
            SaveDocumentStrictUnlocked(primaryDoc, forceCompactWal: true, isMigration: true);
            _lastLoadPerformedMigration = true;
            return primaryDoc;
        }

        if (parseKind == JournalParseKind.LegacyUnversionedArray)
        {
            if (expectedMinGen.HasValue)
            {
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"最新世代記録(Generation={expectedMinGen.Value})が存在する環境で世代番号のない旧形式ジャーナルが検出されました。古いバックアップへの巻き戻りを防ぐため安全停止しました。",
                    journalFailureKind: JournalLoadFailureKind.GenerationMismatch);
            }
            _ = PreservePreMigrationBundleStrictUnlocked(0, 0);
            SaveDocumentStrictUnlocked(primaryDoc, forceCompactWal: true, isMigration: true);
            _lastLoadPerformedMigration = true;
            return primaryDoc;
        }

        if (parseKind == JournalParseKind.UnsupportedFutureSchema)
        {
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"復旧ジャーナル({JournalPath})は未対応の将来スキーマです（原本は変更せず保護しています）: {parseFailureDetail}",
                journalFailureKind: JournalLoadFailureKind.UnsupportedFutureSchema);
        }

        if (parseKind == JournalParseKind.IoError)
        {
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"復旧ジャーナル({JournalPath})の読み取り・アクセスに失敗したため安全停止しました（権限不足・共有違反・I/O障害）: {parseFailureDetail}",
                journalFailureKind: JournalLoadFailureKind.IoOrPermissionError);
        }

        var (copyOk, copyPath, copyNote) = TryCreateDiagnosticCorruptCopy(JournalPath);
        string kindLabel = parseFailureKind switch
        {
            JournalLoadFailureKind.JsonSyntaxError => "JSON構文不正",
            JournalLoadFailureKind.IntegrityHashMismatch => "整合性ハッシュ不一致",
            _ => "スキーマ構造・状態値不正"
        };
        string detailPart = string.IsNullOrWhiteSpace(parseFailureDetail) ? "" : $"\n詳細: {parseFailureDetail}";
        throw new NonRetryableTransferException(
            SafeUploadOutcome.RecoveryRequired,
            $"復旧ジャーナル({JournalPath})の読み込み検証に失敗したため安全停止しました（分類={kindLabel}）。{detailPart}\n{copyNote}",
            journalFailureKind: parseFailureKind == JournalLoadFailureKind.None ? JournalLoadFailureKind.InvalidSchemaStructureOrEnum : parseFailureKind,
            diagnosticBackupPath: copyPath,
            diagnosticBackupSucceeded: copyOk);
    }

    private static bool _lastLoadPerformedMigration;

    /// <summary>
    /// v2.7.20: 転送バッチ開始前の共通復旧ジャーナル事前検証・自動移行。
    /// 常にディスクから最新状態を再読込（キャッシュ破棄）するため、修復後の再試行でも即座に正常復帰できる。
    /// </summary>
    public static JournalPreflightResult PreflightCheckAndMigrateStrict()
    {
        try
        {
            return ExecuteWithLock(() =>
            {
                InvalidateBatchCacheUnlocked();
                _lastLoadPerformedMigration = false;
                bool needPriorFin;
                lock (LocalBatchScopeSync)
                {
                    needPriorFin = _pendingBatchFinalization && _localActiveBatchScopeCount == 0;
                }
                if (needPriorFin)
                {
                    FinalizeBatchUnderCrossProcessLockUnlocked();
                    lock (LocalBatchScopeSync)
                    {
                        if (_localActiveBatchScopeCount == 0) _pendingBatchFinalization = false;
                    }
                }
                var doc = LoadDocumentStrictUnlocked();
                if (HasAnyPendingClaimReleaseRepairs())
                {
                    int repCount = RepairPendingClaimReleasesUnlocked(doc, out var repairedKeys, out var obsoleteKeys);
                    CommitPendingRepairRemovals(obsoleteKeys);
                    if (repCount > 0)
                    {
                        SaveDocumentStrictUnlocked(doc, forceCompactWal: true, requireDurableFlush: true);
                        CommitPendingRepairRemovals(repairedKeys);
                    }
                }
                bool migrated = _lastLoadPerformedMigration;
                _lastLoadPerformedMigration = false;
                return new JournalPreflightResult(
                    IsHealthy: true,
                    WasMigrated: migrated,
                    EntryCount: doc.Entries.Count,
                    SchemaVersion: doc.SchemaVersion,
                    Generation: doc.Generation);
            });
        }
        catch (NonRetryableTransferException nrex)
        {
            var fk = nrex.JournalFailureKind != JournalLoadFailureKind.None
                ? nrex.JournalFailureKind
                : JournalLoadFailureKind.InvalidSchemaStructureOrEnum;
            return new JournalPreflightResult(
                IsHealthy: false,
                WasMigrated: false,
                EntryCount: 0,
                SchemaVersion: 0,
                Generation: 0,
                FailureKind: fk,
                DiagnosticMessage: nrex.Message,
                BackupCopyPath: nrex.DiagnosticBackupPath,
                BackupCopySucceeded: nrex.DiagnosticBackupSucceeded);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new JournalPreflightResult(
                IsHealthy: false,
                WasMigrated: false,
                EntryCount: 0,
                SchemaVersion: 0,
                Generation: 0,
                FailureKind: JournalLoadFailureKind.IoOrPermissionError,
                DiagnosticMessage: $"復旧ジャーナルのアクセスに失敗しました ({ex.GetType().Name}): {ex.Message}");
        }
        catch (TimeoutException tex)
        {
            return new JournalPreflightResult(
                IsHealthy: false,
                WasMigrated: false,
                EntryCount: 0,
                SchemaVersion: 0,
                Generation: 0,
                FailureKind: JournalLoadFailureKind.IoOrPermissionError,
                DiagnosticMessage: $"他プロセスの復旧ジャーナル排他ロック解放待機がタイムアウトしました: {tex.Message}");
        }
        catch (Exception ex)
        {
            var kind = ex.Message.Contains("ロック", StringComparison.Ordinal) || ex is TimeoutException
                ? JournalLoadFailureKind.IoOrPermissionError
                : JournalLoadFailureKind.InvalidSchemaStructureOrEnum;
            return new JournalPreflightResult(
                IsHealthy: false,
                WasMigrated: false,
                EntryCount: 0,
                SchemaVersion: 0,
                Generation: 0,
                FailureKind: kind,
                DiagnosticMessage: ex.Message);
        }
    }

    /// <summary>
    /// v2.7.23 (R5): 名前付き Mutex の取得・読み込み・原本保全・移行・解放を
    /// UI スレッド外の単一ワーカースレッド上で完結させ、UI 描画・ログ更新・停止操作の応答性を維持する。
    /// </summary>
    public static Task<JournalPreflightResult> PreflightCheckAndMigrateAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            return PreflightCheckAndMigrateStrict();
        }, ct);
    }

    private static bool IsRiskyJournalState(UploadJournalState state)
        => state is UploadJournalState.CommitStateUnknown
            or UploadJournalState.ManualReviewRequired
            or UploadJournalState.RollbackPending
            or UploadJournalState.OldStagedPending;

    private static bool IsRiskyJournalEntry(UploadJournalEntry? entry)
        => entry != null && (IsRiskyJournalState(entry.State) || entry.PendingStrictApproval || entry.PreservationPhase != PreservationTransactionPhase.None);

    /// <summary>
    /// v1.9.0: recovery_journal.wal が存在する場合、SHA-256 ハッシュチェーンと世代・連番を厳格検証したうえで
    /// primaryDoc.Entries へ順番に再生適用する。旧世代残骸は安全清掃し、改ざん・破損は安全停止する。
    /// </summary>
    /// <summary>
    /// v2.3.1 (P1-03): SchemaVersion=6 (v1.9.0〜v2.2.0) のベース JSON に紐づく未反映 WAL を
    /// UploadJournalEntryV6 形式で SHA-256 ハッシュチェーン検証・再生する。
    /// 検証に失敗した場合は安全停止し、旧 WAL を削除しない。
    /// </summary>
    /// <summary>
    /// v2.3.3 (P2-03): SchemaVersion=7 (v2.3.0〜v2.3.2) のベース JSON に紐づく未反映 WAL を
    /// UploadJournalEntryV7 形式で SHA-256 ハッシュチェーン検証・再生する。
    /// </summary>
    /// <summary>
    /// v2.3.6: SchemaVersion=8 (v2.3.3〜v2.3.5) のベース JSON に紐づく未反映 WAL を
    /// UploadJournalEntryV8 形式で SHA-256 ハッシュチェーン検証・再生する。
    /// </summary>
    /// <summary>
    /// v2.3.9 (P1-04): SchemaVersion=9 (v2.3.6〜v2.3.8) のベース JSON に紐づく未反映 WAL を
    /// UploadJournalEntryV9 形式で SHA-256 ハッシュチェーン検証・再生する。
    /// </summary>
    /// <summary>
    /// v2.3.10 (P2-02): SchemaVersion=10 (v2.3.9) のベース JSON に紐づく未反映 WAL を
    /// UploadJournalEntryV10 形式で SHA-256 ハッシュチェーン検証・再生する。
    /// </summary>
    /// <summary>
    /// v2.3.11 (P2-02): SchemaVersion=11 (v2.3.10) のベース JSON に紐づく未反映 WAL を
    /// UploadJournalEntryV11 形式で SHA-256 ハッシュチェーン検証・再生する。
    /// </summary>
    /// <summary>
    /// v2.7.20: SchemaVersion=13（v2.7.7 以前の 47 プロパティ形式および v2.7.8〜v2.7.19 の 48 プロパティ形式）の
    /// 未反映 WAL レコードを実保存形式で SHA-256 ハッシュチェーン検証・再生してから SchemaVersion=14 へ無損失移行する。
    /// 主ファイルが空 (Entries: []) で旧形式 U WAL のみが残っているケースも正確に検証・再生する。
    /// </summary>
    private static void ApplyLegacyV13WalBeforeMigrationStrictUnlocked(
        List<UploadJournalEntry> migratedEntries,
        long baseGeneration,
        bool? primaryHadOriginJobId)
    {
        string wp = WalPath;
        if (!PathExistsOrThrowIfInaccessible(wp)) return;

        string[] lines;
        try { lines = File.ReadAllLines(wp, new UTF8Encoding(false)); }
        catch (Exception ex)
        {
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"旧スキーマ(v13)移行前の復旧ジャーナルWAL({wp})の読み込みに失敗したため安全停止しました: {ex.Message}",
                ex,
                journalFailureKind: JournalLoadFailureKind.IoOrPermissionError);
        }

        long expectedSeq = 1;
        string expectedPrevH = ComputeWalGenesisHash(baseGeneration);
        bool sawOlderGenOnly = false;
        bool sawCurrentGen = false;

        foreach (string rawLine in lines)
        {
            if (string.IsNullOrWhiteSpace(rawLine)) continue;

            bool? entryHasOriginJobId = null;
            try
            {
                using var lineDoc = JsonDocument.Parse(rawLine);
                if (lineDoc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    var (cOk, cPath, cNote) = TryCreateDiagnosticCorruptCopy(wp);
                    throw new NonRetryableTransferException(
                        SafeUploadOutcome.RecoveryRequired,
                        $"旧スキーマ(v13)移行前の復旧ジャーナルWAL({wp})のレコード形式が不正です。\n{cNote}",
                        journalFailureKind: JournalLoadFailureKind.WalParseError,
                        diagnosticBackupPath: cPath,
                        diagnosticBackupSucceeded: cOk);
                }
                if (lineDoc.RootElement.TryGetProperty("Entry", out var entryEl) && entryEl.ValueKind == JsonValueKind.Object)
                {
                    entryHasOriginJobId = entryEl.TryGetProperty("OriginJobId", out _);
                }
            }
            catch (NonRetryableTransferException) { throw; }
            catch (Exception ex)
            {
                var (cOk, cPath, cNote) = TryCreateDiagnosticCorruptCopy(wp);
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ(v13)移行前の復旧ジャーナルWAL({wp})のJSON解析に失敗したため安全停止しました: {ex.Message}\n{cNote}",
                    ex,
                    journalFailureKind: JournalLoadFailureKind.WalParseError,
                    diagnosticBackupPath: cPath,
                    diagnosticBackupSucceeded: cOk);
            }

            if (primaryHadOriginJobId == false && entryHasOriginJobId == true)
            {
                var (cOk, cPath, cNote) = TryCreateDiagnosticCorruptCopy(wp);
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ(v13・OriginJobIdなし)主ファイルと OriginJobId付きWALレコードの不整合を検知したため安全停止しました。\n{cNote}",
                    journalFailureKind: JournalLoadFailureKind.WalIntegrityMismatch,
                    diagnosticBackupPath: cPath,
                    diagnosticBackupSucceeded: cOk);
            }

            long recG;
            long recSeq;
            string recOp;
            string recId;
            string recPrevH;
            string recH;
            string entryJson;
            UploadJournalEntry? convertedEntry = null;

            if (entryHasOriginJobId == false)
            {
                UploadJournalWalRecordV13Pre278? rec;
                try { rec = JsonSerializer.Deserialize<UploadJournalWalRecordV13Pre278>(rawLine, WalJsonOpts); }
                catch (Exception ex)
                {
                    var (cOk, cPath, cNote) = TryCreateDiagnosticCorruptCopy(wp);
                    throw new NonRetryableTransferException(
                        SafeUploadOutcome.RecoveryRequired,
                        $"旧スキーマ(v13)移行前の復旧ジャーナルWAL({wp})が破損しているため安全停止しました。\n{cNote}",
                        ex,
                        journalFailureKind: JournalLoadFailureKind.WalParseError,
                        diagnosticBackupPath: cPath,
                        diagnosticBackupSucceeded: cOk);
                }
                if (rec == null || string.IsNullOrWhiteSpace(rec.Id) || string.IsNullOrWhiteSpace(rec.H))
                {
                    var (cOk, cPath, cNote) = TryCreateDiagnosticCorruptCopy(wp);
                    throw new NonRetryableTransferException(
                        SafeUploadOutcome.RecoveryRequired,
                        $"旧スキーマ(v13)移行前の復旧ジャーナルWAL({wp})に不正なレコードが含まれているため安全停止しました。\n{cNote}",
                        journalFailureKind: JournalLoadFailureKind.WalParseError,
                        diagnosticBackupPath: cPath,
                        diagnosticBackupSucceeded: cOk);
                }
                recG = rec.G; recSeq = rec.Seq; recOp = rec.Op; recId = rec.Id; recPrevH = rec.PrevH; recH = rec.H;
                if (rec.Entry != null)
                {
                    if (!Enum.IsDefined(typeof(UploadJournalState), rec.Entry.State) ||
                        !Enum.IsDefined(typeof(LocalBackupRequirement), rec.Entry.LocalBackupRequirement) ||
                        !Enum.IsDefined(typeof(UnknownCauseKind), rec.Entry.LastUnknownCause) ||
                        !Enum.IsDefined(typeof(AutoRecoveryMode), rec.Entry.LastRecoveryMode) ||
                        !Enum.IsDefined(typeof(ManualReviewReasonCode), rec.Entry.ManualReviewReasonCode) ||
                        (rec.Entry.PriorStateBeforeManualReview.HasValue && !Enum.IsDefined(typeof(UploadJournalState), rec.Entry.PriorStateBeforeManualReview.Value)) ||
                        !Enum.IsDefined(typeof(PreservationTransactionPhase), rec.Entry.PreservationPhase))
                    {
                        throw new NonRetryableTransferException(
                            SafeUploadOutcome.RecoveryRequired,
                            $"旧スキーマ(v13)移行前の復旧ジャーナルWAL({wp})に不正な状態値が含まれているため安全停止しました。",
                            journalFailureKind: JournalLoadFailureKind.InvalidSchemaStructureOrEnum);
                    }
                    rec.Entry.StagedCurrentMainHistory ??= new List<string>();
                    rec.Entry.LocalBackupPath ??= "";
                    rec.Entry.LocalBackupSha256 ??= "";
                    rec.Entry.LocalBackupSnapshotDir ??= "";
                    rec.Entry.LocalBackupManifestPath ??= "";
                    rec.Entry.NextReverifyAfterUtc ??= "";
                    rec.Entry.PendingStrictApprovalOperation ??= "";
                    rec.Entry.LastVerifiedServerSummary ??= "";
                    rec.Entry.ManualReviewBlockingReason ??= "";
                    rec.Entry.PreservationDirectory ??= "";
                    rec.Entry.PreservationManifestPath ??= "";
                    rec.Entry.PreservationManifestSha256 ??= "";
                    rec.Entry.LinkedPriorPreservationManifestPath ??= "";
                    rec.Entry.ExpectedNewSha256 ??= "";
                    rec.Entry.PriorPreservedEntryId ??= "";
                    rec.Entry.RetainedServerAuxiliaryPaths ??= new List<string>();
                    entryJson = JsonSerializer.Serialize(rec.Entry, WalJsonOpts);
                    convertedEntry = ConvertV13Pre278ToCurrent(rec.Entry);
                }
                else
                {
                    entryJson = "";
                }
            }
            else
            {
                UploadJournalWalRecordV13WithOriginJobId? rec;
                try { rec = JsonSerializer.Deserialize<UploadJournalWalRecordV13WithOriginJobId>(rawLine, WalJsonOpts); }
                catch (Exception ex)
                {
                    var (cOk, cPath, cNote) = TryCreateDiagnosticCorruptCopy(wp);
                    throw new NonRetryableTransferException(
                        SafeUploadOutcome.RecoveryRequired,
                        $"旧スキーマ(v13)移行前の復旧ジャーナルWAL({wp})が破損しているため安全停止しました。\n{cNote}",
                        ex,
                        journalFailureKind: JournalLoadFailureKind.WalParseError,
                        diagnosticBackupPath: cPath,
                        diagnosticBackupSucceeded: cOk);
                }
                if (rec == null || string.IsNullOrWhiteSpace(rec.Id) || string.IsNullOrWhiteSpace(rec.H))
                {
                    var (cOk, cPath, cNote) = TryCreateDiagnosticCorruptCopy(wp);
                    throw new NonRetryableTransferException(
                        SafeUploadOutcome.RecoveryRequired,
                        $"旧スキーマ(v13)移行前の復旧ジャーナルWAL({wp})に不正なレコードが含まれているため安全停止しました。\n{cNote}",
                        journalFailureKind: JournalLoadFailureKind.WalParseError,
                        diagnosticBackupPath: cPath,
                        diagnosticBackupSucceeded: cOk);
                }
                recG = rec.G; recSeq = rec.Seq; recOp = rec.Op; recId = rec.Id; recPrevH = rec.PrevH; recH = rec.H;
                if (rec.Entry != null)
                {
                    if (!Enum.IsDefined(typeof(UploadJournalState), rec.Entry.State) ||
                        !Enum.IsDefined(typeof(LocalBackupRequirement), rec.Entry.LocalBackupRequirement) ||
                        !Enum.IsDefined(typeof(UnknownCauseKind), rec.Entry.LastUnknownCause) ||
                        !Enum.IsDefined(typeof(AutoRecoveryMode), rec.Entry.LastRecoveryMode) ||
                        !Enum.IsDefined(typeof(ManualReviewReasonCode), rec.Entry.ManualReviewReasonCode) ||
                        (rec.Entry.PriorStateBeforeManualReview.HasValue && !Enum.IsDefined(typeof(UploadJournalState), rec.Entry.PriorStateBeforeManualReview.Value)) ||
                        !Enum.IsDefined(typeof(PreservationTransactionPhase), rec.Entry.PreservationPhase))
                    {
                        throw new NonRetryableTransferException(
                            SafeUploadOutcome.RecoveryRequired,
                            $"旧スキーマ(v13)移行前の復旧ジャーナルWAL({wp})に不正な状態値が含まれているため安全停止しました。",
                            journalFailureKind: JournalLoadFailureKind.InvalidSchemaStructureOrEnum);
                    }
                    rec.Entry.OriginJobId ??= "";
                    rec.Entry.StagedCurrentMainHistory ??= new List<string>();
                    rec.Entry.LocalBackupPath ??= "";
                    rec.Entry.LocalBackupSha256 ??= "";
                    rec.Entry.LocalBackupSnapshotDir ??= "";
                    rec.Entry.LocalBackupManifestPath ??= "";
                    rec.Entry.NextReverifyAfterUtc ??= "";
                    rec.Entry.PendingStrictApprovalOperation ??= "";
                    rec.Entry.LastVerifiedServerSummary ??= "";
                    rec.Entry.ManualReviewBlockingReason ??= "";
                    rec.Entry.PreservationDirectory ??= "";
                    rec.Entry.PreservationManifestPath ??= "";
                    rec.Entry.PreservationManifestSha256 ??= "";
                    rec.Entry.LinkedPriorPreservationManifestPath ??= "";
                    rec.Entry.ExpectedNewSha256 ??= "";
                    rec.Entry.PriorPreservedEntryId ??= "";
                    rec.Entry.RetainedServerAuxiliaryPaths ??= new List<string>();
                    entryJson = JsonSerializer.Serialize(rec.Entry, WalJsonOpts);
                    convertedEntry = ConvertV13WithOriginJobIdToCurrent(rec.Entry);
                }
                else
                {
                    entryJson = "";
                }
            }

            if (recG < baseGeneration)
            {
                if (sawCurrentGen)
                    throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"旧スキーマ(v13)移行前の復旧ジャーナルWAL({wp})に世代混在が検出されたため安全停止しました。", journalFailureKind: JournalLoadFailureKind.GenerationMismatch);
                sawOlderGenOnly = true;
                continue;
            }
            if (recG > baseGeneration)
                throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"旧スキーマ(v13)移行前の復旧ジャーナルWAL({wp})の世代({recG})がベース世代({baseGeneration})より新しいため安全停止しました。", journalFailureKind: JournalLoadFailureKind.GenerationMismatch);
            if (sawOlderGenOnly)
                throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"旧スキーマ(v13)移行前の復旧ジャーナルWAL({wp})に旧世代と現世代の混在が検出されたため安全停止しました。", journalFailureKind: JournalLoadFailureKind.GenerationMismatch);

            sawCurrentGen = true;
            string computedH = ComputeWalRecordHashFromEntryJson(recPrevH, recG, recSeq, recOp, recId, entryJson);
            if (recSeq != expectedSeq ||
                !string.Equals(recPrevH, expectedPrevH, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(recH, computedH, StringComparison.OrdinalIgnoreCase))
            {
                var (cOk, cPath, cNote) = TryCreateDiagnosticCorruptCopy(wp);
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ(v13)移行前の復旧ジャーナルWAL({wp})のハッシュチェーンまたは連番不整合を検知したため安全停止しました。\n{cNote}",
                    journalFailureKind: JournalLoadFailureKind.WalIntegrityMismatch,
                    diagnosticBackupPath: cPath,
                    diagnosticBackupSucceeded: cOk);
            }

            if (string.Equals(recOp, "D", StringComparison.Ordinal))
            {
                migratedEntries.RemoveAll(x => string.Equals(x.Id, recId, StringComparison.Ordinal));
            }
            else if (string.Equals(recOp, "U", StringComparison.Ordinal) && convertedEntry != null)
            {
                int idx = migratedEntries.FindIndex(x => string.Equals(x.Id, recId, StringComparison.Ordinal));
                if (idx >= 0) migratedEntries[idx] = convertedEntry;
                else migratedEntries.Add(convertedEntry);
            }
            else
            {
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ(v13)移行前の復旧ジャーナルWAL({wp})に未知の操作種別({recOp})が検出されたため安全停止しました。",
                    journalFailureKind: JournalLoadFailureKind.WalParseError);
            }

            expectedPrevH = recH;
            expectedSeq++;
        }
    }

    private static void ApplyLegacyV12WalBeforeMigrationStrictUnlocked(List<UploadJournalEntryV12> v12Entries, long baseGeneration)
    {
        string wp = WalPath;
        if (!PathExistsOrThrowIfInaccessible(wp)) return;

        string[] lines;
        try { lines = File.ReadAllLines(wp, new UTF8Encoding(false)); }
        catch (Exception ex)
        {
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"旧スキーマ(v12)移行前の復旧ジャーナルWAL({wp})の読み込みに失敗したため安全停止しました: {ex.Message}", ex);
        }

        long expectedSeq = 1;
        string expectedPrevH = ComputeWalGenesisHash(baseGeneration);
        bool sawOlderGenOnly = false;
        bool sawCurrentGen = false;

        foreach (string rawLine in lines)
        {
            if (string.IsNullOrWhiteSpace(rawLine)) continue;
            UploadJournalWalRecordV12? rec;
            try { rec = JsonSerializer.Deserialize<UploadJournalWalRecordV12>(rawLine, WalJsonOpts); }
            catch (Exception ex)
            {
                string corruptWal = $"{wp}.corrupt.{DateTime.Now:yyyyMMddHHmmss}";
                try { File.Copy(wp, corruptWal, overwrite: true); } catch { }
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ(v12)移行前の復旧ジャーナルWAL({wp})が破損しているため安全停止しました。\n退避先: {corruptWal}", ex);
            }

            if (rec == null || string.IsNullOrWhiteSpace(rec.Id) || string.IsNullOrWhiteSpace(rec.H))
            {
                string corruptWal = $"{wp}.corrupt.{DateTime.Now:yyyyMMddHHmmss}";
                try { File.Copy(wp, corruptWal, overwrite: true); } catch { }
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ(v12)移行前の復旧ジャーナルWAL({wp})に不正なレコードが含まれているため安全停止しました。\n退避先: {corruptWal}");
            }

            if (rec.G < baseGeneration)
            {
                if (sawCurrentGen) throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"旧スキーマ(v12)移行前の復旧ジャーナルWAL({wp})に世代混在が検出されたため安全停止しました。");
                sawOlderGenOnly = true;
                continue;
            }
            if (rec.G > baseGeneration)
                throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"旧スキーマ(v12)移行前の復旧ジャーナルWAL({wp})の世代({rec.G})がベース世代({baseGeneration})より新しいため安全停止しました。");
            if (sawOlderGenOnly)
                throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"旧スキーマ(v12)移行前の復旧ジャーナルWAL({wp})に旧世代と現世代の混在が検出されたため安全停止しました。");

            sawCurrentGen = true;
            if (rec.Entry != null)
            {
                if (!Enum.IsDefined(typeof(UploadJournalState), rec.Entry.State) ||
                    !Enum.IsDefined(typeof(LocalBackupRequirement), rec.Entry.LocalBackupRequirement) ||
                    !Enum.IsDefined(typeof(UnknownCauseKind), rec.Entry.LastUnknownCause) ||
                    !Enum.IsDefined(typeof(AutoRecoveryMode), rec.Entry.LastRecoveryMode) ||
                    !Enum.IsDefined(typeof(ManualReviewReasonCode), rec.Entry.ManualReviewReasonCode) ||
                    (rec.Entry.PriorStateBeforeManualReview.HasValue && !Enum.IsDefined(typeof(UploadJournalState), rec.Entry.PriorStateBeforeManualReview.Value)) ||
                    !Enum.IsDefined(typeof(PreservationTransactionPhase), rec.Entry.PreservationPhase))
                {
                    throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"旧スキーマ(v12)移行前の復旧ジャーナルWAL({wp})に不正な状態値が含まれているため安全停止しました。");
                }
                rec.Entry.StagedCurrentMainHistory ??= new List<string>();
                rec.Entry.LocalBackupPath ??= "";
                rec.Entry.LocalBackupSha256 ??= "";
                rec.Entry.LocalBackupSnapshotDir ??= "";
                rec.Entry.LocalBackupManifestPath ??= "";
                rec.Entry.NextReverifyAfterUtc ??= "";
                rec.Entry.PendingStrictApprovalOperation ??= "";
                rec.Entry.LastVerifiedServerSummary ??= "";
                rec.Entry.ManualReviewBlockingReason ??= "";
                rec.Entry.PreservationDirectory ??= "";
                rec.Entry.PreservationManifestPath ??= "";
                rec.Entry.PreservationManifestSha256 ??= "";
                rec.Entry.LinkedPriorPreservationManifestPath ??= "";
                rec.Entry.ExpectedNewSha256 ??= "";
                rec.Entry.PriorPreservedEntryId ??= "";
            }

            string entryJson = rec.Entry != null ? JsonSerializer.Serialize(rec.Entry, WalJsonOpts) : "";
            string computedH = ComputeWalRecordHashFromEntryJson(rec.PrevH, rec.G, rec.Seq, rec.Op, rec.Id, entryJson);
            if (rec.Seq != expectedSeq ||
                !string.Equals(rec.PrevH, expectedPrevH, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(rec.H, computedH, StringComparison.OrdinalIgnoreCase))
            {
                string corruptWal = $"{wp}.corrupt.{DateTime.Now:yyyyMMddHHmmss}";
                try { File.Copy(wp, corruptWal, overwrite: true); } catch { }
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ(v12)移行前の復旧ジャーナルWAL({wp})のハッシュチェーンまたは連番不整合を検知したため安全停止しました。\n退避先: {corruptWal}");
            }

            if (string.Equals(rec.Op, "D", StringComparison.Ordinal))
            {
                v12Entries.RemoveAll(x => string.Equals(x.Id, rec.Id, StringComparison.Ordinal));
            }
            else if (string.Equals(rec.Op, "U", StringComparison.Ordinal) && rec.Entry != null)
            {
                int idx = v12Entries.FindIndex(x => string.Equals(x.Id, rec.Id, StringComparison.Ordinal));
                if (idx >= 0) v12Entries[idx] = rec.Entry;
                else v12Entries.Add(rec.Entry);
            }
            else
            {
                throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"旧スキーマ(v12)移行前の復旧ジャーナルWAL({wp})に未知の操作種別({rec.Op})が検出されたため安全停止しました。");
            }

            expectedPrevH = rec.H;
            expectedSeq++;
        }
    }

    private static void ApplyLegacyV11WalBeforeMigrationStrictUnlocked(List<UploadJournalEntryV11> v11Entries, long baseGeneration)
    {
        string wp = WalPath;
        if (!PathExistsOrThrowIfInaccessible(wp)) return;

        string[] lines;
        try { lines = File.ReadAllLines(wp, new UTF8Encoding(false)); }
        catch (Exception ex)
        {
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"旧スキーマ(v11)移行前の復旧ジャーナルWAL({wp})の読み込みに失敗したため安全停止しました: {ex.Message}", ex);
        }

        long expectedSeq = 1;
        string expectedPrevH = ComputeWalGenesisHash(baseGeneration);
        bool sawOlderGenOnly = false;
        bool sawCurrentGen = false;

        foreach (string rawLine in lines)
        {
            if (string.IsNullOrWhiteSpace(rawLine)) continue;
            UploadJournalWalRecordV11? rec;
            try { rec = JsonSerializer.Deserialize<UploadJournalWalRecordV11>(rawLine, WalJsonOpts); }
            catch (Exception ex)
            {
                string corruptWal = $"{wp}.corrupt.{DateTime.Now:yyyyMMddHHmmss}";
                try { File.Copy(wp, corruptWal, overwrite: true); } catch { }
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ(v11)移行前の復旧ジャーナルWAL({wp})が破損しているため安全停止しました。\n退避先: {corruptWal}", ex);
            }

            if (rec == null || string.IsNullOrWhiteSpace(rec.Id) || string.IsNullOrWhiteSpace(rec.H))
            {
                string corruptWal = $"{wp}.corrupt.{DateTime.Now:yyyyMMddHHmmss}";
                try { File.Copy(wp, corruptWal, overwrite: true); } catch { }
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ(v11)移行前の復旧ジャーナルWAL({wp})に不正なレコードが含まれているため安全停止しました。\n退避先: {corruptWal}");
            }

            if (rec.G < baseGeneration)
            {
                if (sawCurrentGen) throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"旧スキーマ(v11)移行前の復旧ジャーナルWAL({wp})に世代混在が検出されたため安全停止しました。");
                sawOlderGenOnly = true;
                continue;
            }
            if (rec.G > baseGeneration)
                throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"旧スキーマ(v11)移行前の復旧ジャーナルWAL({wp})の世代({rec.G})がベース世代({baseGeneration})より新しいため安全停止しました。");
            if (sawOlderGenOnly)
                throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"旧スキーマ(v11)移行前の復旧ジャーナルWAL({wp})に旧世代と現世代の混在が検出されたため安全停止しました。");

            sawCurrentGen = true;
            if (rec.Entry != null)
            {
                if (!Enum.IsDefined(typeof(UploadJournalState), rec.Entry.State) ||
                    !Enum.IsDefined(typeof(LocalBackupRequirement), rec.Entry.LocalBackupRequirement) ||
                    !Enum.IsDefined(typeof(UnknownCauseKind), rec.Entry.LastUnknownCause) ||
                    !Enum.IsDefined(typeof(AutoRecoveryMode), rec.Entry.LastRecoveryMode) ||
                    !Enum.IsDefined(typeof(ManualReviewReasonCode), rec.Entry.ManualReviewReasonCode) ||
                    (rec.Entry.PriorStateBeforeManualReview.HasValue && !Enum.IsDefined(typeof(UploadJournalState), rec.Entry.PriorStateBeforeManualReview.Value)) ||
                    !Enum.IsDefined(typeof(PreservationTransactionPhase), rec.Entry.PreservationPhase))
                {
                    throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"旧スキーマ(v11)移行前の復旧ジャーナルWAL({wp})に不正な状態値が含まれているため安全停止しました。");
                }
                rec.Entry.StagedCurrentMainHistory ??= new List<string>();
                rec.Entry.LocalBackupPath ??= "";
                rec.Entry.LocalBackupSha256 ??= "";
                rec.Entry.LocalBackupSnapshotDir ??= "";
                rec.Entry.LocalBackupManifestPath ??= "";
                rec.Entry.NextReverifyAfterUtc ??= "";
                rec.Entry.PendingStrictApprovalOperation ??= "";
                rec.Entry.LastVerifiedServerSummary ??= "";
                rec.Entry.ManualReviewBlockingReason ??= "";
                rec.Entry.PreservationDirectory ??= "";
                rec.Entry.PreservationManifestPath ??= "";
                rec.Entry.PreservationManifestSha256 ??= "";
                rec.Entry.LinkedPriorPreservationManifestPath ??= "";
                rec.Entry.ExpectedNewSha256 ??= "";
            }

            string entryJson = rec.Entry != null ? JsonSerializer.Serialize(rec.Entry, WalJsonOpts) : "";
            string computedH = ComputeWalRecordHashFromEntryJson(rec.PrevH, rec.G, rec.Seq, rec.Op, rec.Id, entryJson);
            if (rec.Seq != expectedSeq ||
                !string.Equals(rec.PrevH, expectedPrevH, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(rec.H, computedH, StringComparison.OrdinalIgnoreCase))
            {
                string corruptWal = $"{wp}.corrupt.{DateTime.Now:yyyyMMddHHmmss}";
                try { File.Copy(wp, corruptWal, overwrite: true); } catch { }
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ(v11)移行前の復旧ジャーナルWAL({wp})のハッシュチェーンまたは連番不整合を検知したため安全停止しました。\n退避先: {corruptWal}");
            }

            if (string.Equals(rec.Op, "D", StringComparison.Ordinal))
            {
                v11Entries.RemoveAll(x => string.Equals(x.Id, rec.Id, StringComparison.Ordinal));
            }
            else if (string.Equals(rec.Op, "U", StringComparison.Ordinal) && rec.Entry != null)
            {
                int idx = v11Entries.FindIndex(x => string.Equals(x.Id, rec.Id, StringComparison.Ordinal));
                if (idx >= 0) v11Entries[idx] = rec.Entry;
                else v11Entries.Add(rec.Entry);
            }
            else
            {
                throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"旧スキーマ(v11)移行前の復旧ジャーナルWAL({wp})に未知の操作種別({rec.Op})が検出されたため安全停止しました。");
            }

            expectedPrevH = rec.H;
            expectedSeq++;
        }
    }

    private static void ApplyLegacyV10WalBeforeMigrationStrictUnlocked(List<UploadJournalEntryV10> v10Entries, long baseGeneration)
    {
        string wp = WalPath;
        if (!PathExistsOrThrowIfInaccessible(wp)) return;

        string[] lines;
        try { lines = File.ReadAllLines(wp, new UTF8Encoding(false)); }
        catch (Exception ex)
        {
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"旧スキーマ(v10)移行前の復旧ジャーナルWAL({wp})の読み込みに失敗したため安全停止しました: {ex.Message}", ex);
        }

        long expectedSeq = 1;
        string expectedPrevH = ComputeWalGenesisHash(baseGeneration);
        bool sawOlderGenOnly = false;
        bool sawCurrentGen = false;

        foreach (string rawLine in lines)
        {
            if (string.IsNullOrWhiteSpace(rawLine)) continue;
            UploadJournalWalRecordV10? rec;
            try { rec = JsonSerializer.Deserialize<UploadJournalWalRecordV10>(rawLine, WalJsonOpts); }
            catch (Exception ex)
            {
                string corruptWal = $"{wp}.corrupt.{DateTime.Now:yyyyMMddHHmmss}";
                try { File.Copy(wp, corruptWal, overwrite: true); } catch { }
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ(v10)移行前の復旧ジャーナルWAL({wp})が破損しているため安全停止しました。\n退避先: {corruptWal}", ex);
            }

            if (rec == null || string.IsNullOrWhiteSpace(rec.Id) || string.IsNullOrWhiteSpace(rec.H))
            {
                string corruptWal = $"{wp}.corrupt.{DateTime.Now:yyyyMMddHHmmss}";
                try { File.Copy(wp, corruptWal, overwrite: true); } catch { }
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ(v10)移行前の復旧ジャーナルWAL({wp})に不正なレコードが含まれているため安全停止しました。\n退避先: {corruptWal}");
            }

            if (rec.G < baseGeneration)
            {
                if (sawCurrentGen) throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"旧スキーマ(v10)移行前の復旧ジャーナルWAL({wp})に世代混在が検出されたため安全停止しました。");
                sawOlderGenOnly = true;
                continue;
            }
            if (rec.G > baseGeneration)
                throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"旧スキーマ(v10)移行前の復旧ジャーナルWAL({wp})の世代({rec.G})がベース世代({baseGeneration})より新しいため安全停止しました。");
            if (sawOlderGenOnly)
                throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"旧スキーマ(v10)移行前の復旧ジャーナルWAL({wp})に旧世代と現世代の混在が検出されたため安全停止しました。");

            sawCurrentGen = true;
            if (rec.Entry != null)
            {
                if (!Enum.IsDefined(typeof(UploadJournalState), rec.Entry.State) ||
                    !Enum.IsDefined(typeof(LocalBackupRequirement), rec.Entry.LocalBackupRequirement) ||
                    !Enum.IsDefined(typeof(UnknownCauseKind), rec.Entry.LastUnknownCause) ||
                    !Enum.IsDefined(typeof(AutoRecoveryMode), rec.Entry.LastRecoveryMode) ||
                    !Enum.IsDefined(typeof(ManualReviewReasonCode), rec.Entry.ManualReviewReasonCode) ||
                    (rec.Entry.PriorStateBeforeManualReview.HasValue && !Enum.IsDefined(typeof(UploadJournalState), rec.Entry.PriorStateBeforeManualReview.Value)) ||
                    !Enum.IsDefined(typeof(PreservationTransactionPhase), rec.Entry.PreservationPhase))
                {
                    throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"旧スキーマ(v10)移行前の復旧ジャーナルWAL({wp})に不正な状態値が含まれているため安全停止しました。");
                }
                rec.Entry.StagedCurrentMainHistory ??= new List<string>();
                rec.Entry.LocalBackupPath ??= "";
                rec.Entry.LocalBackupSha256 ??= "";
                rec.Entry.LocalBackupSnapshotDir ??= "";
                rec.Entry.LocalBackupManifestPath ??= "";
                rec.Entry.NextReverifyAfterUtc ??= "";
                rec.Entry.PendingStrictApprovalOperation ??= "";
                rec.Entry.LastVerifiedServerSummary ??= "";
                rec.Entry.ManualReviewBlockingReason ??= "";
                rec.Entry.PreservationDirectory ??= "";
                rec.Entry.PreservationManifestPath ??= "";
                rec.Entry.PreservationManifestSha256 ??= "";
                rec.Entry.LinkedPriorPreservationManifestPath ??= "";
            }

            string entryJson = rec.Entry != null ? JsonSerializer.Serialize(rec.Entry, WalJsonOpts) : "";
            string computedH = ComputeWalRecordHashFromEntryJson(rec.PrevH, rec.G, rec.Seq, rec.Op, rec.Id, entryJson);
            if (rec.Seq != expectedSeq ||
                !string.Equals(rec.PrevH, expectedPrevH, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(rec.H, computedH, StringComparison.OrdinalIgnoreCase))
            {
                string corruptWal = $"{wp}.corrupt.{DateTime.Now:yyyyMMddHHmmss}";
                try { File.Copy(wp, corruptWal, overwrite: true); } catch { }
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ(v10)移行前の復旧ジャーナルWAL({wp})のハッシュチェーンまたは連番不整合を検知したため安全停止しました。\n退避先: {corruptWal}");
            }

            if (string.Equals(rec.Op, "D", StringComparison.Ordinal))
            {
                v10Entries.RemoveAll(x => string.Equals(x.Id, rec.Id, StringComparison.Ordinal));
            }
            else if (string.Equals(rec.Op, "U", StringComparison.Ordinal) && rec.Entry != null)
            {
                int idx = v10Entries.FindIndex(x => string.Equals(x.Id, rec.Id, StringComparison.Ordinal));
                if (idx >= 0) v10Entries[idx] = rec.Entry;
                else v10Entries.Add(rec.Entry);
            }
            else
            {
                throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"旧スキーマ(v10)移行前の復旧ジャーナルWAL({wp})に未知の操作種別({rec.Op})が検出されたため安全停止しました。");
            }

            expectedPrevH = rec.H;
            expectedSeq++;
        }
    }

    private static void ApplyLegacyV9WalBeforeMigrationStrictUnlocked(List<UploadJournalEntryV9> v9Entries, long baseGeneration)
    {
        string wp = WalPath;
        if (!PathExistsOrThrowIfInaccessible(wp)) return;

        string[] lines;
        try { lines = File.ReadAllLines(wp, new UTF8Encoding(false)); }
        catch (Exception ex)
        {
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"旧スキーマ(v9)移行前の復旧ジャーナルWAL({wp})の読み込みに失敗したため安全停止しました: {ex.Message}", ex);
        }

        long expectedSeq = 1;
        string expectedPrevH = ComputeWalGenesisHash(baseGeneration);
        bool sawOlderGenOnly = false;
        bool sawCurrentGen = false;

        foreach (string rawLine in lines)
        {
            if (string.IsNullOrWhiteSpace(rawLine)) continue;
            UploadJournalWalRecordV9? rec;
            try { rec = JsonSerializer.Deserialize<UploadJournalWalRecordV9>(rawLine, WalJsonOpts); }
            catch (Exception ex)
            {
                string corruptWal = $"{wp}.corrupt.{DateTime.Now:yyyyMMddHHmmss}";
                try { File.Copy(wp, corruptWal, overwrite: true); } catch { }
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ(v9)移行前の復旧ジャーナルWAL({wp})が破損しているため安全停止しました。\n退避先: {corruptWal}", ex);
            }

            if (rec == null || string.IsNullOrWhiteSpace(rec.Id) || string.IsNullOrWhiteSpace(rec.H))
            {
                string corruptWal = $"{wp}.corrupt.{DateTime.Now:yyyyMMddHHmmss}";
                try { File.Copy(wp, corruptWal, overwrite: true); } catch { }
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ(v9)移行前の復旧ジャーナルWAL({wp})に不正なレコードが含まれているため安全停止しました。\n退避先: {corruptWal}");
            }

            if (rec.G < baseGeneration)
            {
                if (sawCurrentGen) throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"旧スキーマ(v9)移行前の復旧ジャーナルWAL({wp})に世代混在が検出されたため安全停止しました。");
                sawOlderGenOnly = true;
                continue;
            }
            if (rec.G > baseGeneration)
                throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"旧スキーマ(v9)移行前の復旧ジャーナルWAL({wp})の世代({rec.G})がベース世代({baseGeneration})より新しいため安全停止しました。");
            if (sawOlderGenOnly)
                throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"旧スキーマ(v9)移行前の復旧ジャーナルWAL({wp})に旧世代と現世代の混在が検出されたため安全停止しました。");

            sawCurrentGen = true;
            if (rec.Entry != null)
            {
                if (!Enum.IsDefined(typeof(UploadJournalState), rec.Entry.State) ||
                    !Enum.IsDefined(typeof(LocalBackupRequirement), rec.Entry.LocalBackupRequirement) ||
                    !Enum.IsDefined(typeof(UnknownCauseKind), rec.Entry.LastUnknownCause) ||
                    !Enum.IsDefined(typeof(AutoRecoveryMode), rec.Entry.LastRecoveryMode) ||
                    !Enum.IsDefined(typeof(ManualReviewReasonCode), rec.Entry.ManualReviewReasonCode) ||
                    (rec.Entry.PriorStateBeforeManualReview.HasValue && !Enum.IsDefined(typeof(UploadJournalState), rec.Entry.PriorStateBeforeManualReview.Value)))
                {
                    throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"旧スキーマ(v9)移行前の復旧ジャーナルWAL({wp})に不正な状態値が含まれているため安全停止しました。");
                }
                rec.Entry.StagedCurrentMainHistory ??= new List<string>();
                rec.Entry.LocalBackupPath ??= "";
                rec.Entry.LocalBackupSha256 ??= "";
                rec.Entry.LocalBackupSnapshotDir ??= "";
                rec.Entry.LocalBackupManifestPath ??= "";
                rec.Entry.NextReverifyAfterUtc ??= "";
                rec.Entry.PendingStrictApprovalOperation ??= "";
                rec.Entry.LastVerifiedServerSummary ??= "";
                rec.Entry.ManualReviewBlockingReason ??= "";
            }

            string entryJson = rec.Entry != null ? JsonSerializer.Serialize(rec.Entry, WalJsonOpts) : "";
            string computedH = ComputeWalRecordHashFromEntryJson(rec.PrevH, rec.G, rec.Seq, rec.Op, rec.Id, entryJson);
            if (rec.Seq != expectedSeq ||
                !string.Equals(rec.PrevH, expectedPrevH, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(rec.H, computedH, StringComparison.OrdinalIgnoreCase))
            {
                string corruptWal = $"{wp}.corrupt.{DateTime.Now:yyyyMMddHHmmss}";
                try { File.Copy(wp, corruptWal, overwrite: true); } catch { }
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ(v9)移行前の復旧ジャーナルWAL({wp})のハッシュチェーンまたは連番不整合を検知したため安全停止しました。\n退避先: {corruptWal}");
            }

            if (string.Equals(rec.Op, "D", StringComparison.Ordinal))
            {
                v9Entries.RemoveAll(x => string.Equals(x.Id, rec.Id, StringComparison.Ordinal));
            }
            else if (string.Equals(rec.Op, "U", StringComparison.Ordinal) && rec.Entry != null)
            {
                int idx = v9Entries.FindIndex(x => string.Equals(x.Id, rec.Id, StringComparison.Ordinal));
                if (idx >= 0) v9Entries[idx] = rec.Entry;
                else v9Entries.Add(rec.Entry);
            }
            else
            {
                throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"旧スキーマ(v9)移行前の復旧ジャーナルWAL({wp})に未知の操作種別({rec.Op})が検出されたため安全停止しました。");
            }

            expectedPrevH = rec.H;
            expectedSeq++;
        }
    }

    private static void ApplyLegacyV8WalBeforeMigrationStrictUnlocked(List<UploadJournalEntryV8> v8Entries, long baseGeneration)
    {
        string wp = WalPath;
        if (!PathExistsOrThrowIfInaccessible(wp)) return;

        string[] lines;
        try { lines = File.ReadAllLines(wp, new UTF8Encoding(false)); }
        catch (Exception ex)
        {
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"旧スキーマ(v8)移行前の復旧ジャーナルWAL({wp})の読み込みに失敗したため安全停止しました: {ex.Message}", ex);
        }

        long expectedSeq = 1;
        string expectedPrevH = ComputeWalGenesisHash(baseGeneration);
        bool sawOlderGenOnly = false;
        bool sawCurrentGen = false;

        foreach (string rawLine in lines)
        {
            if (string.IsNullOrWhiteSpace(rawLine)) continue;
            UploadJournalWalRecordV8? rec;
            try { rec = JsonSerializer.Deserialize<UploadJournalWalRecordV8>(rawLine, WalJsonOpts); }
            catch (Exception ex)
            {
                string corruptWal = $"{wp}.corrupt.{DateTime.Now:yyyyMMddHHmmss}";
                try { File.Copy(wp, corruptWal, overwrite: true); } catch { }
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ(v8)移行前の復旧ジャーナルWAL({wp})が破損しているため安全停止しました。\n退避先: {corruptWal}", ex);
            }

            if (rec == null || string.IsNullOrWhiteSpace(rec.Id) || string.IsNullOrWhiteSpace(rec.H))
            {
                string corruptWal = $"{wp}.corrupt.{DateTime.Now:yyyyMMddHHmmss}";
                try { File.Copy(wp, corruptWal, overwrite: true); } catch { }
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ(v8)移行前の復旧ジャーナルWAL({wp})に不正なレコードが含まれているため安全停止しました。\n退避先: {corruptWal}");
            }

            if (rec.G < baseGeneration)
            {
                if (sawCurrentGen) throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"旧スキーマ(v8)移行前の復旧ジャーナルWAL({wp})に世代混在が検出されたため安全停止しました。");
                sawOlderGenOnly = true;
                continue;
            }
            if (rec.G > baseGeneration)
                throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"旧スキーマ(v8)移行前の復旧ジャーナルWAL({wp})の世代({rec.G})がベース世代({baseGeneration})より新しいため安全停止しました。");
            if (sawOlderGenOnly)
                throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"旧スキーマ(v8)移行前の復旧ジャーナルWAL({wp})に旧世代と現世代の混在が検出されたため安全停止しました。");

            sawCurrentGen = true;
            if (rec.Entry != null)
            {
                if (!Enum.IsDefined(typeof(UploadJournalState), rec.Entry.State) ||
                    !Enum.IsDefined(typeof(LocalBackupRequirement), rec.Entry.LocalBackupRequirement) ||
                    !Enum.IsDefined(typeof(UnknownCauseKind), rec.Entry.LastUnknownCause) ||
                    !Enum.IsDefined(typeof(AutoRecoveryMode), rec.Entry.LastRecoveryMode) ||
                    !Enum.IsDefined(typeof(ManualReviewReasonCode), rec.Entry.ManualReviewReasonCode))
                {
                    throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"旧スキーマ(v8)移行前の復旧ジャーナルWAL({wp})に不正な状態値が含まれているため安全停止しました。");
                }
                rec.Entry.StagedCurrentMainHistory ??= new List<string>();
                rec.Entry.LocalBackupPath ??= "";
                rec.Entry.LocalBackupSha256 ??= "";
                rec.Entry.LocalBackupSnapshotDir ??= "";
                rec.Entry.LocalBackupManifestPath ??= "";
                rec.Entry.NextReverifyAfterUtc ??= "";
                rec.Entry.PendingStrictApprovalOperation ??= "";
            }

            string entryJson = rec.Entry != null ? JsonSerializer.Serialize(rec.Entry, WalJsonOpts) : "";
            string computedH = ComputeWalRecordHashFromEntryJson(rec.PrevH, rec.G, rec.Seq, rec.Op, rec.Id, entryJson);
            if (rec.Seq != expectedSeq ||
                !string.Equals(rec.PrevH, expectedPrevH, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(rec.H, computedH, StringComparison.OrdinalIgnoreCase))
            {
                string corruptWal = $"{wp}.corrupt.{DateTime.Now:yyyyMMddHHmmss}";
                try { File.Copy(wp, corruptWal, overwrite: true); } catch { }
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ(v8)移行前の復旧ジャーナルWAL({wp})のハッシュチェーンまたは連番不整合を検知したため安全停止しました。\n退避先: {corruptWal}");
            }

            if (string.Equals(rec.Op, "D", StringComparison.Ordinal))
            {
                v8Entries.RemoveAll(x => string.Equals(x.Id, rec.Id, StringComparison.Ordinal));
            }
            else if (string.Equals(rec.Op, "U", StringComparison.Ordinal) && rec.Entry != null)
            {
                int idx = v8Entries.FindIndex(x => string.Equals(x.Id, rec.Id, StringComparison.Ordinal));
                if (idx >= 0) v8Entries[idx] = rec.Entry;
                else v8Entries.Add(rec.Entry);
            }
            else
            {
                throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, $"旧スキーマ(v8)移行前の復旧ジャーナルWAL({wp})に未知の操作種別({rec.Op})が検出されたため安全停止しました。");
            }

            expectedPrevH = rec.H;
            expectedSeq++;
        }
    }

    private static void ApplyLegacyV7WalBeforeMigrationStrictUnlocked(List<UploadJournalEntryV7> v7Entries, long baseGeneration)
    {
        string wp = WalPath;
        if (!PathExistsOrThrowIfInaccessible(wp))
        {
            return;
        }

        string[] lines;
        try
        {
            lines = File.ReadAllLines(wp, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"旧スキーマ(v7)移行前の復旧ジャーナルWAL({wp})の読み込みに失敗したため安全停止しました: {ex.Message}",
                ex);
        }

        long expectedSeq = 1;
        string expectedPrevH = ComputeWalGenesisHash(baseGeneration);
        bool sawOlderGenOnly = false;
        bool sawCurrentGen = false;

        foreach (string rawLine in lines)
        {
            if (string.IsNullOrWhiteSpace(rawLine)) continue;
            UploadJournalWalRecordV7? rec;
            try
            {
                rec = JsonSerializer.Deserialize<UploadJournalWalRecordV7>(rawLine, WalJsonOpts);
            }
            catch (Exception ex)
            {
                string corruptWal = $"{wp}.corrupt.{DateTime.Now:yyyyMMddHHmmss}";
                try { File.Copy(wp, corruptWal, overwrite: true); } catch { }
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ(v7)移行前の復旧ジャーナルWAL({wp})が破損しているため安全停止しました。\n退避先: {corruptWal}",
                    ex);
            }

            if (rec == null || string.IsNullOrWhiteSpace(rec.Id) || string.IsNullOrWhiteSpace(rec.H))
            {
                string corruptWal = $"{wp}.corrupt.{DateTime.Now:yyyyMMddHHmmss}";
                try { File.Copy(wp, corruptWal, overwrite: true); } catch { }
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ(v7)移行前の復旧ジャーナルWAL({wp})に不正なレコードが含まれているため安全停止しました。\n退避先: {corruptWal}");
            }

            if (rec.G < baseGeneration)
            {
                if (sawCurrentGen)
                {
                    throw new NonRetryableTransferException(
                        SafeUploadOutcome.RecoveryRequired,
                        $"旧スキーマ(v7)移行前の復旧ジャーナルWAL({wp})に世代混在が検出されたため安全停止しました。");
                }
                sawOlderGenOnly = true;
                continue;
            }
            if (rec.G > baseGeneration)
            {
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ(v7)移行前の復旧ジャーナルWAL({wp})の世代({rec.G})がベース世代({baseGeneration})より新しいため、ベース巻き戻りの可能性を検知して安全停止しました。");
            }
            if (sawOlderGenOnly)
            {
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ(v7)移行前の復旧ジャーナルWAL({wp})に旧世代と現世代の混在が検出されたため安全停止しました。");
            }

            sawCurrentGen = true;
            if (rec.Entry != null)
            {
                if (!Enum.IsDefined(typeof(UploadJournalState), rec.Entry.State) ||
                    !Enum.IsDefined(typeof(LocalBackupRequirement), rec.Entry.LocalBackupRequirement) ||
                    !Enum.IsDefined(typeof(UnknownCauseKind), rec.Entry.LastUnknownCause) ||
                    !Enum.IsDefined(typeof(AutoRecoveryMode), rec.Entry.LastRecoveryMode) ||
                    !Enum.IsDefined(typeof(ManualReviewReasonCode), rec.Entry.ManualReviewReasonCode))
                {
                    throw new NonRetryableTransferException(
                        SafeUploadOutcome.RecoveryRequired,
                        $"旧スキーマ(v7)移行前の復旧ジャーナルWAL({wp})に不正な状態値が含まれているため安全停止しました。");
                }
                rec.Entry.StagedCurrentMainHistory ??= new List<string>();
                rec.Entry.LocalBackupPath ??= "";
                rec.Entry.LocalBackupSha256 ??= "";
                rec.Entry.LocalBackupSnapshotDir ??= "";
                rec.Entry.LocalBackupManifestPath ??= "";
                rec.Entry.NextReverifyAfterUtc ??= "";
            }

            string entryJson = rec.Entry != null ? JsonSerializer.Serialize(rec.Entry, WalJsonOpts) : "";
            string computedH = ComputeWalRecordHashFromEntryJson(rec.PrevH, rec.G, rec.Seq, rec.Op, rec.Id, entryJson);
            if (rec.Seq != expectedSeq ||
                !string.Equals(rec.PrevH, expectedPrevH, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(rec.H, computedH, StringComparison.OrdinalIgnoreCase))
            {
                string corruptWal = $"{wp}.corrupt.{DateTime.Now:yyyyMMddHHmmss}";
                try { File.Copy(wp, corruptWal, overwrite: true); } catch { }
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ(v7)移行前の復旧ジャーナルWAL({wp})のハッシュチェーンまたは連番不整合を検知したため安全停止しました。\n退避先: {corruptWal}");
            }

            if (string.Equals(rec.Op, "D", StringComparison.Ordinal))
            {
                v7Entries.RemoveAll(x => string.Equals(x.Id, rec.Id, StringComparison.Ordinal));
            }
            else if (string.Equals(rec.Op, "U", StringComparison.Ordinal) && rec.Entry != null)
            {
                int idx = v7Entries.FindIndex(x => string.Equals(x.Id, rec.Id, StringComparison.Ordinal));
                if (idx >= 0) v7Entries[idx] = rec.Entry;
                else v7Entries.Add(rec.Entry);
            }
            else
            {
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ(v7)移行前の復旧ジャーナルWAL({wp})に未知の操作種別({rec.Op})が検出されたため安全停止しました。");
            }

            expectedPrevH = rec.H;
            expectedSeq++;
        }
    }

    private static void ApplyLegacyV6WalBeforeMigrationStrictUnlocked(List<UploadJournalEntryV6> v6Entries, long baseGeneration)
    {
        string wp = WalPath;
        if (!PathExistsOrThrowIfInaccessible(wp))
        {
            return;
        }

        string[] lines;
        try
        {
            lines = File.ReadAllLines(wp, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"旧スキーマ移行前の復旧ジャーナルWAL({wp})の読み込みに失敗したため安全停止しました: {ex.Message}",
                ex);
        }

        long expectedSeq = 1;
        string expectedPrevH = ComputeWalGenesisHash(baseGeneration);
        bool sawOlderGenOnly = false;
        bool sawCurrentGen = false;

        foreach (string rawLine in lines)
        {
            if (string.IsNullOrWhiteSpace(rawLine)) continue;
            UploadJournalWalRecordV6? rec;
            try
            {
                rec = JsonSerializer.Deserialize<UploadJournalWalRecordV6>(rawLine, WalJsonOpts);
            }
            catch (Exception ex)
            {
                string corruptWal = $"{wp}.corrupt.{DateTime.Now:yyyyMMddHHmmss}";
                try { File.Copy(wp, corruptWal, overwrite: true); } catch { }
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ移行前の復旧ジャーナルWAL({wp})が破損しているため安全停止しました。\n退避先: {corruptWal}",
                    ex);
            }

            if (rec == null || string.IsNullOrWhiteSpace(rec.Id) || string.IsNullOrWhiteSpace(rec.H))
            {
                string corruptWal = $"{wp}.corrupt.{DateTime.Now:yyyyMMddHHmmss}";
                try { File.Copy(wp, corruptWal, overwrite: true); } catch { }
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ移行前の復旧ジャーナルWAL({wp})に不正なレコードが含まれているため安全停止しました。\n退避先: {corruptWal}");
            }

            if (rec.G < baseGeneration)
            {
                if (sawCurrentGen)
                {
                    throw new NonRetryableTransferException(
                        SafeUploadOutcome.RecoveryRequired,
                        $"旧スキーマ移行前の復旧ジャーナルWAL({wp})に世代混在が検出されたため安全停止しました。");
                }
                sawOlderGenOnly = true;
                continue;
            }
            if (rec.G > baseGeneration)
            {
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ移行前の復旧ジャーナルWAL({wp})の世代({rec.G})がベース世代({baseGeneration})より新しいため、ベース巻き戻りの可能性を検知して安全停止しました。");
            }
            if (sawOlderGenOnly)
            {
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ移行前の復旧ジャーナルWAL({wp})に旧世代と現世代の混在が検出されたため安全停止しました。");
            }

            sawCurrentGen = true;
            if (rec.Entry != null)
            {
                if (!Enum.IsDefined(typeof(UploadJournalState), rec.Entry.State) ||
                    !Enum.IsDefined(typeof(LocalBackupRequirement), rec.Entry.LocalBackupRequirement))
                {
                    throw new NonRetryableTransferException(
                        SafeUploadOutcome.RecoveryRequired,
                        $"旧スキーマ移行前の復旧ジャーナルWAL({wp})に不正な状態値が含まれているため安全停止しました。");
                }
                rec.Entry.StagedCurrentMainHistory ??= new List<string>();
                rec.Entry.LocalBackupPath ??= "";
                rec.Entry.LocalBackupSha256 ??= "";
                rec.Entry.LocalBackupSnapshotDir ??= "";
                rec.Entry.LocalBackupManifestPath ??= "";
            }

            string entryJson = rec.Entry != null ? JsonSerializer.Serialize(rec.Entry, WalJsonOpts) : "";
            string computedH = ComputeWalRecordHashFromEntryJson(rec.PrevH, rec.G, rec.Seq, rec.Op, rec.Id, entryJson);
            if (rec.Seq != expectedSeq ||
                !string.Equals(rec.PrevH, expectedPrevH, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(rec.H, computedH, StringComparison.OrdinalIgnoreCase))
            {
                string corruptWal = $"{wp}.corrupt.{DateTime.Now:yyyyMMddHHmmss}";
                try { File.Copy(wp, corruptWal, overwrite: true); } catch { }
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ移行前の復旧ジャーナルWAL({wp})のハッシュチェーンまたは連番不整合を検知したため安全停止しました。\n退避先: {corruptWal}");
            }

            if (string.Equals(rec.Op, "D", StringComparison.Ordinal))
            {
                v6Entries.RemoveAll(x => string.Equals(x.Id, rec.Id, StringComparison.Ordinal));
            }
            else if (string.Equals(rec.Op, "U", StringComparison.Ordinal) && rec.Entry != null)
            {
                int idx = v6Entries.FindIndex(x => string.Equals(x.Id, rec.Id, StringComparison.Ordinal));
                if (idx >= 0) v6Entries[idx] = rec.Entry;
                else v6Entries.Add(rec.Entry);
            }
            else
            {
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"旧スキーマ移行前の復旧ジャーナルWAL({wp})に未知の操作種別({rec.Op})が検出されたため安全停止しました。");
            }

            expectedPrevH = rec.H;
            expectedSeq++;
        }
    }

    private static void ApplyWalIfPresentStrictUnlocked(UploadJournalDocument primaryDoc)
    {
        string wp = WalPath;
        if (!PathExistsOrThrowIfInaccessible(wp))
        {
            _walAppendBlockedByStaleWalFile = false;
            _walBaseGen = primaryDoc.Generation;
            _walSeq = 0;
            _walLineCount = 0;
            _walChainHash = ComputeWalGenesisHash(primaryDoc.Generation);
            return;
        }

        string[] lines;
        try
        {
            lines = File.ReadAllLines(wp, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"復旧ジャーナルWAL({wp})の読み込みに失敗したため安全停止しました: {ex.Message}",
                ex,
                journalFailureKind: JournalLoadFailureKind.IoOrPermissionError);
        }

        long expectedSeq = 1;
        string expectedPrevH = ComputeWalGenesisHash(primaryDoc.Generation);
        int applied = 0;
        bool sawOlderGenOnly = false;
        bool sawCurrentGen = false;

        foreach (string rawLine in lines)
        {
            if (string.IsNullOrWhiteSpace(rawLine)) continue;
            UploadJournalWalRecord? rec;
            try
            {
                rec = JsonSerializer.Deserialize<UploadJournalWalRecord>(rawLine, WalJsonOpts);
            }
            catch (Exception ex)
            {
                var (cOk, cPath, cNote) = TryCreateDiagnosticCorruptCopy(wp);
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"復旧ジャーナルWAL({wp})が破損しているため安全停止しました。\n{cNote}",
                    ex,
                    journalFailureKind: JournalLoadFailureKind.WalParseError,
                    diagnosticBackupPath: cPath,
                    diagnosticBackupSucceeded: cOk);
            }

            if (rec == null || string.IsNullOrWhiteSpace(rec.Id) || string.IsNullOrWhiteSpace(rec.H))
            {
                var (cOk, cPath, cNote) = TryCreateDiagnosticCorruptCopy(wp);
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"復旧ジャーナルWAL({wp})に不正なレコードが含まれているため安全停止しました。\n{cNote}",
                    journalFailureKind: JournalLoadFailureKind.WalParseError,
                    diagnosticBackupPath: cPath,
                    diagnosticBackupSucceeded: cOk);
            }

            if (rec.G < primaryDoc.Generation)
            {
                if (sawCurrentGen)
                {
                    throw new NonRetryableTransferException(
                        SafeUploadOutcome.RecoveryRequired,
                        $"復旧ジャーナルWAL({wp})に世代混在が検出されたため安全停止しました。",
                        journalFailureKind: JournalLoadFailureKind.GenerationMismatch);
                }
                sawOlderGenOnly = true;
                continue;
            }
            if (rec.G > primaryDoc.Generation)
            {
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"復旧ジャーナルWAL({wp})の世代({rec.G})がベース世代({primaryDoc.Generation})より新しいため、ベース巻き戻りの可能性を検知して安全停止しました。",
                    journalFailureKind: JournalLoadFailureKind.GenerationMismatch);
            }
            if (sawOlderGenOnly)
            {
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"復旧ジャーナルWAL({wp})に旧世代と現世代の混在が検出されたため安全停止しました。",
                    journalFailureKind: JournalLoadFailureKind.GenerationMismatch);
            }

            sawCurrentGen = true;
            if (rec.Seq != expectedSeq ||
                !string.Equals(rec.PrevH, expectedPrevH, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(rec.H, ComputeWalRecordHash(rec), StringComparison.OrdinalIgnoreCase))
            {
                var (cOk, cPath, cNote) = TryCreateDiagnosticCorruptCopy(wp);
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"復旧ジャーナルWAL({wp})のハッシュチェーンまたは連番不整合（改ざん・途中欠落）を検知したため安全停止しました。\n{cNote}",
                    journalFailureKind: JournalLoadFailureKind.WalIntegrityMismatch,
                    diagnosticBackupPath: cPath,
                    diagnosticBackupSucceeded: cOk);
            }

            if (string.Equals(rec.Op, "D", StringComparison.Ordinal))
            {
                primaryDoc.Entries.RemoveAll(x => string.Equals(x.Id, rec.Id, StringComparison.Ordinal));
            }
            else if (string.Equals(rec.Op, "U", StringComparison.Ordinal) && rec.Entry != null)
            {
                if (!Enum.IsDefined(typeof(UploadJournalState), rec.Entry.State) ||
                    !Enum.IsDefined(typeof(LocalBackupRequirement), rec.Entry.LocalBackupRequirement) ||
                    !Enum.IsDefined(typeof(UnknownCauseKind), rec.Entry.LastUnknownCause) ||
                    !Enum.IsDefined(typeof(AutoRecoveryMode), rec.Entry.LastRecoveryMode) ||
                    !Enum.IsDefined(typeof(ManualReviewReasonCode), rec.Entry.ManualReviewReasonCode) ||
                    (rec.Entry.PriorStateBeforeManualReview.HasValue && !Enum.IsDefined(typeof(UploadJournalState), rec.Entry.PriorStateBeforeManualReview.Value)) ||
                    !Enum.IsDefined(typeof(PreservationTransactionPhase), rec.Entry.PreservationPhase))
                {
                    var (cOk, cPath, cNote) = TryCreateDiagnosticCorruptCopy(wp);
                    throw new NonRetryableTransferException(
                        SafeUploadOutcome.RecoveryRequired,
                        $"復旧ジャーナルWAL({wp})に不正な状態値が含まれているため安全停止しました。\n{cNote}",
                        journalFailureKind: JournalLoadFailureKind.InvalidSchemaStructureOrEnum,
                        diagnosticBackupPath: cPath,
                        diagnosticBackupSucceeded: cOk);
                }
                rec.Entry.OriginJobId ??= "";
                rec.Entry.StagedCurrentMainHistory ??= new List<string>();
                rec.Entry.LocalBackupPath ??= "";
                rec.Entry.LocalBackupSha256 ??= "";
                rec.Entry.LocalBackupSnapshotDir ??= "";
                rec.Entry.LocalBackupManifestPath ??= "";
                rec.Entry.NextReverifyAfterUtc ??= "";
                rec.Entry.PendingStrictApprovalOperation ??= "";
                rec.Entry.LastVerifiedServerSummary ??= "";
                rec.Entry.ManualReviewBlockingReason ??= "";
                rec.Entry.PreservationDirectory ??= "";
                rec.Entry.PreservationManifestPath ??= "";
                rec.Entry.PreservationManifestSha256 ??= "";
                rec.Entry.LinkedPriorPreservationManifestPath ??= "";
                rec.Entry.ExpectedNewSha256 ??= "";
                rec.Entry.PriorPreservedEntryId ??= "";
                rec.Entry.RetainedServerAuxiliaryPaths ??= new List<string>();
                int idx = primaryDoc.Entries.FindIndex(x => string.Equals(x.Id, rec.Id, StringComparison.Ordinal));
                if (idx >= 0) primaryDoc.Entries[idx] = rec.Entry;
                else primaryDoc.Entries.Add(rec.Entry);
            }
            else
            {
                throw new NonRetryableTransferException(
                    SafeUploadOutcome.RecoveryRequired,
                    $"復旧ジャーナルWAL({wp})に未知の操作種別({rec.Op})が検出されたため安全停止しました。",
                    journalFailureKind: JournalLoadFailureKind.WalParseError);
            }

            expectedPrevH = rec.H;
            expectedSeq++;
            applied++;
        }

        if (sawOlderGenOnly && !sawCurrentGen)
        {
            try { File.Delete(wp); } catch { }
            _walAppendBlockedByStaleWalFile = File.Exists(wp);
            _walBaseGen = primaryDoc.Generation;
            _walSeq = 0;
            _walLineCount = 0;
            _walChainHash = ComputeWalGenesisHash(primaryDoc.Generation);
            return;
        }

        _walAppendBlockedByStaleWalFile = false;
        _walBaseGen = primaryDoc.Generation;
        _walSeq = expectedSeq - 1;
        _walLineCount = applied;
        _walChainHash = expectedPrevH;
    }

    private static bool TryAppendWalMutationUnlocked(UploadJournalDocument doc, string op, string entryId, UploadJournalEntry? entry)
    {
        if (_activeBatchScopeDepth <= 0) return false;
        if (IsRiskyJournalEntry(entry)) return false;
        // v2.7.23 (Performance): 既に主ファイルへ永続化済みの無関係な過去リスクエントリが存在しても、
        // 今回変更する対象エントリ自体が非リスク状態であれば WAL 3.0 高速追記を維持する。
        int existingIdx = FindEntryIndexFastUnlocked(doc, entryId);
        if (existingIdx >= 0 && existingIdx < doc.Entries.Count && IsRiskyJournalEntry(doc.Entries[existingIdx]))
            return false;

        // v2.7.23 (R1): 旧世代 WAL が削除失敗により残存している間は、同一ファイルへ新世代レコードを絶対に追記させない。
        if (_walAppendBlockedByStaleWalFile || (_walSeq == 0 && File.Exists(WalPath)))
        {
            try { if (File.Exists(WalPath)) File.Delete(WalPath); } catch { }
            if (File.Exists(WalPath))
            {
                _walAppendBlockedByStaleWalFile = true;
                return false;
            }
            _walAppendBlockedByStaleWalFile = false;
        }

        int threshold = ResolveEffectiveWalCompactionThreshold(doc.Entries.Count);
        if (_walLineCount + 1 >= threshold) return false;

        if (doc.Generation <= 0 || (!ReferenceEquals(doc, _cachedDoc) && !File.Exists(JournalPath)))
        {
            return false;
        }

        string dir = EffectiveDirectory;
        if (!string.IsNullOrEmpty(dir) &&
            (!_securedDirOnce || !string.Equals(_securedDirPath, dir, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(dir)))
        {
            PlatformServices.AppDataPaths.EnsureSecureDirectory(dir);
            _securedDirOnce = true;
            _securedDirPath = dir;
        }

        if (_walBaseGen != doc.Generation || string.IsNullOrEmpty(_walChainHash))
        {
            _walBaseGen = doc.Generation;
            _walSeq = 0;
            _walLineCount = 0;
            _walChainHash = ComputeWalGenesisHash(doc.Generation);
        }

        long nextSeq = _walSeq + 1;
        string prevH = _walChainHash;

        // v2.1.0 (Auto-Journal / WAL 3.0) + P3-01 (v2.2.0):
        // 1) Entry を再利用 UTF-8 バッファへ直接シリアライズ（中間 string / byte[] 確保ゼロ）
        // 2) SHA-256 入力 "{prevH}|{G}|{Seq}|{Op}|{Id}|{entryUtf8}" を再利用 UTF-8 バッファ上で直接構築・ハッシュ算出
        // 3) WAL 1 行 JSON を再利用 UTF-8 バッファへ WriteRawValue(ReadOnlySpan<byte>) で直接構築し、1 回の Write で追記＆即クローズ
        // 4) 64KB 超過バッファは finally で即座にトリム解放する
        string recHash;
        try
        {
        var entryBuf = AcquireScratchBufferUnlocked(ref _walEntryUtf8Buf, 1024);
        if (entry != null)
        {
            if (_walEntryWriter == null) _walEntryWriter = new Utf8JsonWriter(entryBuf);
            else _walEntryWriter.Reset(entryBuf);
            JsonSerializer.Serialize(_walEntryWriter, entry, WalJsonOpts);
            _walEntryWriter.Flush();
        }
        ReadOnlySpan<byte> entryUtf8 = entryBuf.WrittenSpan;

        var hashBuf = AcquireScratchBufferUnlocked(ref _walHashInputBuf, entryUtf8.Length + 256);
        AppendUtf8String(hashBuf, prevH);
        AppendAsciiByte(hashBuf, (byte)'|');
        AppendInt64Ascii(hashBuf, doc.Generation);
        AppendAsciiByte(hashBuf, (byte)'|');
        AppendInt64Ascii(hashBuf, nextSeq);
        AppendAsciiByte(hashBuf, (byte)'|');
        AppendUtf8String(hashBuf, op);
        AppendAsciiByte(hashBuf, (byte)'|');
        AppendUtf8String(hashBuf, entryId);
        AppendAsciiByte(hashBuf, (byte)'|');
        if (!entryUtf8.IsEmpty)
        {
            Span<byte> entryDest = hashBuf.GetSpan(entryUtf8.Length);
            entryUtf8.CopyTo(entryDest);
            hashBuf.Advance(entryUtf8.Length);
        }
        Span<byte> shaBytes = stackalloc byte[32];
        SHA256.HashData(hashBuf.WrittenSpan, shaBytes);
        recHash = FormatSha256LowerHex(shaBytes);

        var lineBuf = AcquireScratchBufferUnlocked(ref _walLineBuf, entryUtf8.Length + 384);
        if (_walLineWriter == null) _walLineWriter = new Utf8JsonWriter(lineBuf);
        else _walLineWriter.Reset(lineBuf);
        _walLineWriter.WriteStartObject();
        _walLineWriter.WriteNumber("G", doc.Generation);
        _walLineWriter.WriteNumber("Seq", nextSeq);
        _walLineWriter.WriteString("Op", op);
        _walLineWriter.WriteString("Id", entryId);
        if (entry != null)
        {
            _walLineWriter.WritePropertyName("Entry");
            _walLineWriter.WriteRawValue(entryUtf8, skipInputValidation: true);
        }
        else
        {
            _walLineWriter.WriteNull("Entry");
        }
        _walLineWriter.WriteString("PrevH", prevH);
        _walLineWriter.WriteString("H", recHash);
        _walLineWriter.WriteEndObject();
        _walLineWriter.Flush();
        AppendAsciiByte(lineBuf, (byte)'\n');

        string wp = WalPath;
        bool walWasNew = !_cachedWalExists && !File.Exists(wp);
        try
        {
            using (var fs = new FileStream(wp, FileMode.Append, FileAccess.Write, FileShare.Read, 4096, FileOptions.None))
            {
                fs.Write(lineBuf.WrittenSpan);
            }
            if (walWasNew)
            {
                PlatformServices.AppDataPaths.EnsureSecureFile(wp);
            }
        }
        catch (Exception ex)
        {
            InvalidateBatchCacheUnlocked();
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"復旧ジャーナルWAL({wp})の追記に失敗しました（データ保護のため操作を中止します）: {ex.Message}",
                ex,
                journalFailureKind: JournalLoadFailureKind.IoOrPermissionError);
        }
        }
        finally
        {
            TrimOversizedWalScratchBuffersUnlocked();
        }

        _walSeq = nextSeq;
        _walLineCount++;
        _walChainHash = recHash;
        Interlocked.Increment(ref _walAppendCount);
        CaptureBatchCacheStatUnlocked(doc, walOnlyUpdate: true);
        return true;
    }

    internal static Action<long, bool, bool>? OnPrimarySavedForTest { get; set; }

    private static void SaveDocumentStrictUnlocked(
        UploadJournalDocument doc,
        bool forceCompactWal = false,
        bool isMigration = false,
        bool requireDurableFlush = false)
    {
        OnBeforeSaveDocumentForTest?.Invoke();
        bool inBatch = _activeBatchScopeDepth > 0;
        bool hasRiskyState = doc.Entries.Any(IsRiskyJournalEntry);
        bool durableFlush = requireDurableFlush || isMigration || !inBatch || forceCompactWal;

        try
        {
            string dir = EffectiveDirectory;
            if (!string.IsNullOrEmpty(dir) &&
                (!_securedDirOnce || !string.Equals(_securedDirPath, dir, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(dir)))
            {
                PlatformServices.AppDataPaths.EnsureSecureDirectory(dir);
                _securedDirOnce = true;
                _securedDirPath = dir;
            }

            if (!inBatch || !_batchBackupSeeded || isMigration)
            {
                if (PathExistsOrThrowIfInaccessible(JournalPath) && TryParseJournalFile(JournalPath, out _) != JournalParseKind.Invalid)
                {
                    File.Copy(JournalPath, BackupJournalPath, overwrite: true);
                    if (inBatch) _batchBackupSeeded = true;
                }
            }
        }
        catch (NonRetryableTransferException)
        {
            InvalidateBatchCacheUnlocked();
            throw;
        }
        catch (Exception prepEx)
        {
            // v2.7.26 (N3): ディレクトリ準備や .bak 複製での共有違反・権限障害も構造化共通障害へ統一分類する
            InvalidateBatchCacheUnlocked();
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"復旧ジャーナル保存前のディレクトリ準備またはバックアップ複製({BackupJournalPath})に失敗しました: {prepEx.Message}",
                prepEx,
                journalFailureKind: JournalLoadFailureKind.IoOrPermissionError);
        }

        long sidecarGen = (inBatch && _cachedDoc != null) ? _cachedDoc.Generation : (ReadGenerationSidecarStrict() ?? 0);
        doc.SchemaVersion = UploadJournalDocument.CurrentSchemaVersion;
        doc.WrittenByAppVersion = AutoRecovery3SessionDiagnostics.CurrentAppVersion;
        doc.Generation = Math.Max(doc.Generation, sidecarGen) + 1;
        doc.UpdatedAtUtc = DateTime.UtcNow.ToString("O");
        doc.EntriesSha256 = ComputeEntriesSha256(doc.Entries);

        string tmp = $"{JournalPath}.{Guid.NewGuid():N}.ftpdxtmp";
        try
        {
            byte[] jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(doc, JsonOpts));
            using (var jfs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                jfs.Write(jsonBytes, 0, jsonBytes.Length);
                if (durableFlush) jfs.Flush(flushToDisk: true);
            }
            PlatformServices.AppDataPaths.EnsureSecureFile(tmp);
            File.Move(tmp, JournalPath, overwrite: true);
            if (!inBatch || hasRiskyState || requireDurableFlush)
            {
                PlatformServices.AppDataPaths.EnsureSecureFile(JournalPath);
            }
        }
        catch (Exception ex)
        {
            InvalidateBatchCacheUnlocked();
            TryDeleteLocalTempFile(tmp);
            throw new NonRetryableTransferException(
                SafeUploadOutcome.RecoveryRequired,
                $"復旧ジャーナルの永続保存に失敗しました（データ保護のため操作を中止します）: {ex.Message}",
                ex,
                journalFailureKind: JournalLoadFailureKind.IoOrPermissionError);
        }

        if (inBatch && !hasRiskyState && !forceCompactWal && !isMigration && !requireDurableFlush)
        {
            _batchSidecarPending = true;
            if (doc.Generation > _batchHighestPersistedGen) _batchHighestPersistedGen = doc.Generation;
        }
        else
        {
            WriteGenerationSidecarAtomic(doc.Generation, durableFlushToDisk: durableFlush);
            _batchSidecarPending = false;
            if (doc.Generation > _batchHighestPersistedGen) _batchHighestPersistedGen = doc.Generation;
        }

        OnPrimarySavedForTest?.Invoke(doc.Generation, durableFlush, requireDurableFlush);

        bool hadWal = _walLineCount > 0 || File.Exists(WalPath);
        if (hadWal || forceCompactWal)
        {
            try { if (File.Exists(WalPath)) File.Delete(WalPath); } catch { }
            bool walStillExists = File.Exists(WalPath);
            _walAppendBlockedByStaleWalFile = walStillExists;
            if (hadWal && !walStillExists) Interlocked.Increment(ref _walCompactionCount);
        }
        else
        {
            _walAppendBlockedByStaleWalFile = File.Exists(WalPath);
        }
        _walBaseGen = doc.Generation;
        _walSeq = 0;
        _walLineCount = 0;
        _walChainHash = ComputeWalGenesisHash(doc.Generation);

        if (inBatch)
        {
            CaptureBatchCacheStatUnlocked(doc);
        }
    }
}
