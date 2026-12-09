namespace FTPDX;

/// <summary>
/// OS 起動時の自動起動管理ファサード。
/// Windows は HKCU\...\Run レジストリ、macOS は ~/Library/LaunchAgents/*.plist、
/// Linux は ~/.config/autostart/ftpdx.desktop を透過的に切り替える。
/// </summary>
public static class StartupManager
{
    public static bool IsStartupEnabled() => PlatformServices.StartupManager.IsStartupEnabled();
    public static void SetStartupEnabled(bool enabled) => PlatformServices.StartupManager.SetStartupEnabled(enabled);
}
