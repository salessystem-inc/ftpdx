using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace FTPDX;

/// <summary>
/// Windows WinForms 本体起動時に Windows レジストリ自動起動プロバイダを自動登録する。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsRegistryStartupManager : IStartupManager
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "FTPDX";

    [ModuleInitializer]
    internal static void Register()
    {
        if (OperatingSystem.IsWindows())
        {
            PlatformServices.StartupManager = new WindowsRegistryStartupManager();
        }
    }

    public bool IsStartupEnabled()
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

    public void SetStartupEnabled(bool enabled)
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
