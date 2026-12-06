using System;
using System.IO;
using System.Linq;
using Microsoft.Win32;

namespace FTPDX;

/// <summary>
/// Windows 起動時の自動起動（HKCU\Software\Microsoft\Windows\CurrentVersion\Run）を管理するヘルパー。
/// インストール版・ポータブル版のどちらでも管理者権限不要で切り替え可能。
/// </summary>
public static class StartupManager
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "FTPDX";

    public static bool IsStartupEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var val = key?.GetValue(ValueName) as string;
            if (string.IsNullOrWhiteSpace(val)) return false;

            string unquoted = val.Trim().Trim('"');
            return File.Exists(unquoted);
        }
        catch
        {
            return false;
        }
    }

    public static void SetStartupEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true)
            ?? throw new InvalidOperationException("Failed to open Windows Startup registry key.");

        if (enabled)
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            {
                throw new FileNotFoundException("Could not resolve current FTPDX executable path.");
            }
            string fullExe = Path.GetFullPath(exePath);
            if (fullExe.Contains('"') || fullExe.Any(char.IsControl))
            {
                throw new InvalidOperationException("Executable path contains unsafe characters.");
            }
            key.SetValue(ValueName, $"\"{fullExe}\"", RegistryValueKind.String);
        }
        else
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }
}
