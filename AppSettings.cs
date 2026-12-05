using System;
using System.IO;
using System.Text;
using System.Text.Json;

namespace FTPDX;

public class AppSettings
{
    public string ThemeName { get; set; } = "Dark";
    public int WindowWidth { get; set; } = 1240;
    public int WindowHeight { get; set; } = 780;
    public string LastLocalDir { get; set; } = "";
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
            return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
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
