using System;

namespace FTPDX;

/// <summary>
/// v1.1.0: Windows (WinForms) と macOS / Linux (Avalonia UI) で完全に同一の配色を共有するための OS 非依存テーマパレット。
/// </summary>
public sealed record ThemePalette(
    string Name,
    string BgWindowHex,
    string BgPanelHex,
    string BgSubPanelHex,
    string BgPaneBannerHex,
    string BgInputHex,
    string BgListHex,
    string TextPrimaryHex,
    string TextSecondaryHex,
    string AccentPrimaryHex,
    string AccentSuccessHex,
    string AccentDangerHex,
    string AccentWarningHex,
    string BorderColorHex,
    string ButtonBgHex,
    string ButtonHoverHex)
{
    public bool IsDark => string.Equals(Name, "Dark", StringComparison.OrdinalIgnoreCase);

    public static readonly ThemePalette Light = new(
        Name: "Light",
        BgWindowHex: "#F0F4F9",
        BgPanelHex: "#FFFFFF",
        BgSubPanelHex: "#F6F8FC",
        BgPaneBannerHex: "#E8F0FC",
        BgInputHex: "#FFFFFF",
        BgListHex: "#FFFFFF",
        TextPrimaryHex: "#161E2E",
        TextSecondaryHex: "#58667C",
        AccentPrimaryHex: "#2563EB",
        AccentSuccessHex: "#16A34A",
        AccentDangerHex: "#DC2626",
        AccentWarningHex: "#D97706",
        BorderColorHex: "#CBD5E1",
        ButtonBgHex: "#F4F7FB",
        ButtonHoverHex: "#E2EAF5");

    public static readonly ThemePalette Dark = new(
        Name: "Dark",
        BgWindowHex: "#14161C",
        BgPanelHex: "#1D2029",
        BgSubPanelHex: "#232731",
        BgPaneBannerHex: "#262D3E",
        BgInputHex: "#2B2F3B",
        BgListHex: "#191C23",
        TextPrimaryHex: "#ECF0F6",
        TextSecondaryHex: "#9CA6B6",
        AccentPrimaryHex: "#3B82F6",
        AccentSuccessHex: "#22C55E",
        AccentDangerHex: "#EF4444",
        AccentWarningHex: "#F59E0B",
        BorderColorHex: "#383E4D",
        ButtonBgHex: "#303644",
        ButtonHoverHex: "#3F4759");

    public static ThemePalette FromName(string? name)
        => string.Equals(name, "Dark", StringComparison.OrdinalIgnoreCase) ? Dark : Light;

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) return "";
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024L * 1024) return $"{bytes / 1024.0:0.0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):0.00} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):0.00} GB";
    }
}
