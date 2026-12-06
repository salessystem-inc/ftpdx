using System;
using System.IO;
using System.Text;
using System.Text.Json;

namespace FTPDX;

public class AppSettings
{
    public const int CurrentSettingsVersion = 2;

    public int SettingsVersion { get; set; } = CurrentSettingsVersion;
    public string ThemeName { get; set; } = "Light";
    public string LanguageCode { get; set; } = "ja";
    public int WindowWidth { get; set; } = 1280;
    public int WindowHeight { get; set; } = 800;
    public string LastLocalDir { get; set; } = "";
    public bool EnableFolderFilter { get; set; } = true;
    public string LastFilterFolders { get; set; } = "data";
    public int DefaultWorkers { get; set; } = 5;
    public bool SkipSameSize { get; set; } = true;
}

public static class AppSettingsManager
{
    public static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "FTPDX",
        "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new AppSettings();
            string json = File.ReadAllText(FilePath, Encoding.UTF8);
            var loaded = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();

            // v0.1.3以前（Dark既定）からの移行時は既定テーマをLightに更新
            if (loaded.SettingsVersion < AppSettings.CurrentSettingsVersion)
            {
                loaded.ThemeName = "Light";
                loaded.SettingsVersion = AppSettings.CurrentSettingsVersion;
            }
            if (string.IsNullOrWhiteSpace(loaded.LanguageCode))
            {
                loaded.LanguageCode = "ja";
            }
            return loaded;
        }
        catch
        {
            return new AppSettings();
        }
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            settings.SettingsVersion = AppSettings.CurrentSettingsVersion;
            string? dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(settings, JsonOptions);
            string tmpPath = FilePath + ".tmp";
            File.WriteAllText(tmpPath, json, Encoding.UTF8);
            File.Move(tmpPath, FilePath, overwrite: true);
        }
        catch
        {
            // 設定保存失敗でアプリ終了を妨げない
        }
    }
}
