﻿using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace FTPDX;

public class AppSettings
{
    public const int CurrentSettingsVersion = 9;

    public int SettingsVersion { get; set; } = CurrentSettingsVersion;
    public string ThemeName { get; set; } = "Light";
    public string LanguageCode { get; set; } = "ja";
    public int WindowWidth { get; set; } = 1280;
    public int WindowHeight { get; set; } = 800;
    public string LastLocalDir { get; set; } = "";
    public bool EnableFolderFilter { get; set; } = false;
    public string LastFilterFolders { get; set; } = "";
    public int DefaultWorkers { get; set; } = TransferConcurrencyPolicy.DefaultWorkers;
    // v1.5.0 / v1.5.5: 自動最適並列（Auto-Turbo）モード — 既定 ON（5 並列開始→自動昇格・421/429 上限学習）
    public bool EnableAutoTurboConcurrency { get; set; } = true;
    // v1.5.5: ユーザーが GUI 上で Auto-Turbo の ON/OFF を明示的に選択したかを記録するフラグ
    public bool UserExplicitlyConfiguredAutoTurbo { get; set; } = false;
    // v1.6.0: Auto-Turbo 2.0 詳細計測ログの表示 ON/OFF
    public bool EnableDetailedPerformanceLog { get; set; } = false;
    // v1.7.0: Auto-Compression（通信時自動圧縮）— 既定 ON（対応プロトコル・圧縮適性データ時のみ透過適用）
    public bool EnableAutoCompression { get; set; } = true;
    // v1.7.0: ユーザーが明示的に Auto-Compression の ON/OFF を選択したかを記録するフラグ
    public bool UserExplicitlyConfiguredAutoCompression { get; set; } = false;
    // v2.2.0: Auto-Pipeline（転送処理の自動並行化）— 既定 ON（安全条件を満たさない場合は従来方式へ自動切替）
    public bool EnableAutoPipeline { get; set; } = true;
    // v2.2.0: ユーザーが明示的に Auto-Pipeline の ON/OFF を選択したかを記録するフラグ
    public bool UserExplicitlyConfiguredAutoPipeline { get; set; } = false;
    // v2.4.0: Auto-Command 2.0（通信コマンド・往復自動最適化）— 既定 ON（OFF 時は v2.3 系同等の安全通信経路を使用）
    public bool EnableAutoCommand2 { get; set; } = true;
    // v2.4.0: ユーザーが明示的に Auto-Command 2.0 の ON/OFF を選択したかを記録するフラグ
    public bool UserExplicitlyConfiguredAutoCommand2 { get; set; } = false;
    // v2.3.0: Auto-Recovery 2.0 動作モード（Standard=既定 / Strict）
    public AutoRecoveryMode AutoRecoveryMode { get; set; } = AutoRecoveryMode.Standard;
    // v2.3.0: ユーザーが明示的に Auto-Recovery モードを選択したかを記録するフラグ
    public bool UserExplicitlyConfiguredAutoRecoveryMode { get; set; } = false;
    // v2.3.0: 障害連鎖防止 Circuit Breaker 有効化（既定 ON）
    public bool EnableAutoRecoveryCircuitBreaker { get; set; } = true;
    // v2.3.0: 復旧実行時に既存の ManualReviewRequired を安全条件で自動再評価するか（既定 ON）
    public bool EnableAutoReevaluateManualReview { get; set; } = true;
    public bool SkipSameSize { get; set; } = true;
    public bool AlwaysOverwriteOnUpload { get; set; } = false;
    // v2.5.0: アップロード前の確認ダイアログ表示（既定 ON、ダイアログの「確認を省略」で OFF 保存可能）
    public bool ConfirmBeforeUpload { get; set; } = true;
    public bool EnableUploadBackup { get; set; } = false;
    public string UploadBackupDir { get; set; } = "";
    public RemoteOldFileArchiveMode RemoteOldFileArchiveMode { get; set; } = RemoteOldFileArchiveMode.Off;
    public string RemoteArchiveTrashDir { get; set; } = FtpTransferEngine.DefaultRemoteArchiveTrashDir;
    public bool AcknowledgedRemoteArchiveRenameRisk { get; set; } = false;
    public string AcknowledgedRemoteArchiveTrashDir { get; set; } = "";
    // P2-02 (v0.8.2): 接続先(ResourceKey)・モード・退避先パス(大文字小文字区別)ごとのセキュリティ確認済みスコープ一覧
    public List<string> AcknowledgedRemoteArchiveScopes { get; set; } = new();
    public bool ShowHiddenFiles { get; set; } = true;
    public bool EnableDiffHighlight { get; set; } = false;
    public bool ClearSearchOnDirectoryChange { get; set; } = true;
    // v1.4.0: UI/UX レイアウト状態の保持
    public bool ExpandTransferSettings { get; set; } = false;
    public bool CollapseBottomLogPanel { get; set; } = false;
    public bool ExpandDiffLegendDetails { get; set; } = false;
    public const int DefaultBottomPanelHeight = 190;
    public const int MinBottomPanelHeight = 100;
    public const int MaxBottomPanelHeight = 600;

    public int BottomPanelHeight { get; set; } = DefaultBottomPanelHeight;

    /// <summary>
    /// P2-03 (v1.4.3): 下部ログ領域の保存・復元・折りたたみ時で共通使用する正規化範囲 (100～600)。
    /// </summary>
    public static int NormalizeBottomPanelHeight(int value)
        => Math.Clamp(value <= 0 ? DefaultBottomPanelHeight : value, MinBottomPanelHeight, MaxBottomPanelHeight);
}

public static class AppSettingsManager
{
    public static string FilePath => Path.Combine(
        PlatformServices.AppDataPaths.GetAppDataDirectory(),
        "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new AppSettings();
            string json = ReadAllTextShared(FilePath);
            return DeserializeWithMigration(json);
        }
        catch
        {
            return new AppSettings();
        }
    }

    /// <summary>
    /// P2-05 (v1.5.1): 設定 JSON のデシリアライズおよびバージョン間マイグレーション。
    /// ・新規インストール (!File.Exists) では EnableAutoTurboConcurrency = true（既定 ON）。
    /// ・v1.4.x 以前 (SettingsVersion &lt; 4 かつ EnableAutoTurboConcurrency 未記載) からのアップデート時は、
    ///   既存ユーザーが意図的に調整していた手動並列数 (DefaultWorkers) を勝手に上書きしないよう
    ///   EnableAutoTurboConcurrency = false を維持する。
    /// </summary>
    public static AppSettings DeserializeWithMigration(string json)
    {
        bool hasExplicitAutoTurbo = false;
        bool hasExplicitUserAutoTurboFlag = false;
        bool hasExplicitAutoCompression = false;
        bool hasExplicitAutoPipeline = false;
        bool hasExplicitAutoCommand2 = false;
        bool hasExplicitConfirmBeforeUpload = false;
        bool hasExplicitAutoRecoveryMode = false;
        bool hasExplicitCircuitBreaker = false;
        bool hasExplicitReevaluateManualReview = false;
        bool hasExplicitSettingsVersion = false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (string.Equals(prop.Name, nameof(AppSettings.EnableAutoTurboConcurrency), StringComparison.OrdinalIgnoreCase))
                        hasExplicitAutoTurbo = true;
                    if (string.Equals(prop.Name, nameof(AppSettings.UserExplicitlyConfiguredAutoTurbo), StringComparison.OrdinalIgnoreCase))
                        hasExplicitUserAutoTurboFlag = true;
                    if (string.Equals(prop.Name, nameof(AppSettings.EnableAutoCompression), StringComparison.OrdinalIgnoreCase))
                        hasExplicitAutoCompression = true;
                    if (string.Equals(prop.Name, nameof(AppSettings.EnableAutoPipeline), StringComparison.OrdinalIgnoreCase))
                        hasExplicitAutoPipeline = true;
                    if (string.Equals(prop.Name, nameof(AppSettings.EnableAutoCommand2), StringComparison.OrdinalIgnoreCase))
                        hasExplicitAutoCommand2 = true;
                    if (string.Equals(prop.Name, nameof(AppSettings.ConfirmBeforeUpload), StringComparison.OrdinalIgnoreCase))
                        hasExplicitConfirmBeforeUpload = true;
                    if (string.Equals(prop.Name, nameof(AppSettings.AutoRecoveryMode), StringComparison.OrdinalIgnoreCase))
                        hasExplicitAutoRecoveryMode = true;
                    if (string.Equals(prop.Name, nameof(AppSettings.EnableAutoRecoveryCircuitBreaker), StringComparison.OrdinalIgnoreCase))
                        hasExplicitCircuitBreaker = true;
                    if (string.Equals(prop.Name, nameof(AppSettings.EnableAutoReevaluateManualReview), StringComparison.OrdinalIgnoreCase))
                        hasExplicitReevaluateManualReview = true;
                    if (string.Equals(prop.Name, nameof(AppSettings.SettingsVersion), StringComparison.OrdinalIgnoreCase))
                        hasExplicitSettingsVersion = true;
                }
            }
        }
        catch { }

        var loaded = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();

        // v0.1.3以前（Dark既定）からの移行時は既定テーマをLightに更新
        if (loaded.SettingsVersion < 2)
        {
            loaded.ThemeName = "Light";
        }

        // v0.4.x以前（抽出ON＋"data"既定）から移行時は、未変更の既定値ならOFF・空欄へ移行
        if (loaded.SettingsVersion < 3)
        {
            if (loaded.EnableFolderFilter &&
                string.Equals(loaded.LastFilterFolders?.Trim(), "data", StringComparison.OrdinalIgnoreCase))
            {
                loaded.EnableFolderFilter = false;
                loaded.LastFilterFolders = "";
            }
        }

        // P2-05 (v1.5.1) / v1.5.5:
        // ・新規インストールおよび既定並列数 (5) のまま未変更の既存環境では Auto-Turbo を既定 ON とする。
        // ・v1.4.x 以前から手動で既定以外の並列数 (例: 3並列) を意図設定していた既存環境では手動設定を維持する。
        // ・GUI でユーザーが明示的に ON/OFF を切り替えた場合 (UserExplicitlyConfiguredAutoTurbo=true) は常にその選択を尊重する。
        if (!loaded.UserExplicitlyConfiguredAutoTurbo && (!hasExplicitSettingsVersion || loaded.SettingsVersion < 5))
        {
            if (loaded.DefaultWorkers == TransferConcurrencyPolicy.DefaultWorkers)
            {
                loaded.EnableAutoTurboConcurrency = true;
            }
            else if (!hasExplicitAutoTurbo && (!hasExplicitSettingsVersion || loaded.SettingsVersion < 4))
            {
                loaded.EnableAutoTurboConcurrency = false;
            }
        }
        else if (hasExplicitUserAutoTurboFlag && loaded.UserExplicitlyConfiguredAutoTurbo)
        {
            // 明示選択済み値をそのまま保持
        }

        // v1.7.0: 既存バージョン (SettingsVersion < 6 かつ EnableAutoCompression 未記載) からのアップデート時は既定 ON とする。
        // ユーザーが明示的に OFF へ設定した場合は再起動・アップデート後も OFF を確実に保持する。
        if (!hasExplicitAutoCompression && !loaded.UserExplicitlyConfiguredAutoCompression && (!hasExplicitSettingsVersion || loaded.SettingsVersion < 6))
        {
            loaded.EnableAutoCompression = true;
        }

        // v2.2.0: 既存バージョン (SettingsVersion < 7 かつ EnableAutoPipeline 未記載) からのアップデート時は既定 ON とする。
        // ユーザーが明示的に OFF へ設定した場合は再起動・アップデート後も OFF を確実に保持する。
        if (!hasExplicitAutoPipeline && !loaded.UserExplicitlyConfiguredAutoPipeline && (!hasExplicitSettingsVersion || loaded.SettingsVersion < 7))
        {
            loaded.EnableAutoPipeline = true;
        }

        // v2.3.0: 既存バージョン (SettingsVersion < 8) からのアップデート時は Auto-Recovery 2.0 の安全既定値を補完する。
        if (!hasExplicitAutoRecoveryMode && !loaded.UserExplicitlyConfiguredAutoRecoveryMode && (!hasExplicitSettingsVersion || loaded.SettingsVersion < 8))
        {
            loaded.AutoRecoveryMode = AutoRecoveryMode.Standard;
        }
        if (!hasExplicitCircuitBreaker && (!hasExplicitSettingsVersion || loaded.SettingsVersion < 8))
        {
            loaded.EnableAutoRecoveryCircuitBreaker = true;
        }
        if (!hasExplicitReevaluateManualReview && (!hasExplicitSettingsVersion || loaded.SettingsVersion < 8))
        {
            loaded.EnableAutoReevaluateManualReview = true;
        }
        if (!Enum.IsDefined(typeof(AutoRecoveryMode), loaded.AutoRecoveryMode))
        {
            loaded.AutoRecoveryMode = AutoRecoveryMode.Standard;
        }

        // v2.4.0: 既存バージョン (SettingsVersion < 9 かつ EnableAutoCommand2 未記載) からのアップデート時は既定 ON とする。
        if (!hasExplicitAutoCommand2 && !loaded.UserExplicitlyConfiguredAutoCommand2 && (!hasExplicitSettingsVersion || loaded.SettingsVersion < 9))
        {
            loaded.EnableAutoCommand2 = true;
        }

        // v2.5.0: ConfirmBeforeUpload 未記載の既存設定ファイルは既定 ON (true) で安全移行する
        if (!hasExplicitConfirmBeforeUpload)
        {
            loaded.ConfirmBeforeUpload = true;
        }

        loaded.SettingsVersion = AppSettings.CurrentSettingsVersion;

        if (string.IsNullOrWhiteSpace(loaded.LanguageCode))
        {
            loaded.LanguageCode = "ja";
        }
        if (loaded.LastFilterFolders == null)
        {
            loaded.LastFilterFolders = "";
        }
        if (loaded.UploadBackupDir == null)
        {
            loaded.UploadBackupDir = "";
        }
        if (!Enum.IsDefined(typeof(RemoteOldFileArchiveMode), loaded.RemoteOldFileArchiveMode))
        {
            loaded.RemoteOldFileArchiveMode = RemoteOldFileArchiveMode.Off;
        }
        if (string.IsNullOrWhiteSpace(loaded.RemoteArchiveTrashDir))
        {
            loaded.RemoteArchiveTrashDir = FtpTransferEngine.DefaultRemoteArchiveTrashDir;
        }
        if (loaded.AcknowledgedRemoteArchiveTrashDir == null)
        {
            loaded.AcknowledgedRemoteArchiveTrashDir = "";
        }
        if (loaded.AcknowledgedRemoteArchiveScopes == null)
        {
            loaded.AcknowledgedRemoteArchiveScopes = new List<string>();
        }
        loaded.DefaultWorkers = Math.Clamp(loaded.DefaultWorkers <= 0 ? TransferConcurrencyPolicy.DefaultWorkers : loaded.DefaultWorkers, 1, TransferConcurrencyPolicy.MaxWorkersHttpCloud);
        loaded.BottomPanelHeight = AppSettings.NormalizeBottomPanelHeight(loaded.BottomPanelHeight);
        return loaded;
    }

    public static void Save(AppSettings settings)
    {
        string tmpPath = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            settings.SettingsVersion = AppSettings.CurrentSettingsVersion;
            string? dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir)) PlatformServices.AppDataPaths.EnsureSecureDirectory(dir);

            string json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(tmpPath, json, Encoding.UTF8);
            PlatformServices.AppDataPaths.EnsureSecureFile(tmpPath);
            File.Move(tmpPath, FilePath, overwrite: true);
            PlatformServices.AppDataPaths.EnsureSecureFile(FilePath);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            // 設定保存失敗でアプリ終了を妨げない
        }
    }

    private static string ReadAllTextShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return sr.ReadToEnd();
    }
}
