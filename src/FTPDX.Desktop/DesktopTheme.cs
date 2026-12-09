using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace FTPDX.Desktop;

internal sealed class DesktopTheme
{
    public ThemePalette Palette { get; }
    public bool IsDark => Palette.IsDark;

    public IBrush BgWindow { get; }
    public IBrush BgPanel { get; }
    public IBrush BgSubPanel { get; }
    public IBrush BgPaneBanner { get; }
    public IBrush BgInput { get; }
    public IBrush BgList { get; }
    public IBrush TextPrimary { get; }
    public IBrush TextSecondary { get; }
    public IBrush AccentPrimary { get; }
    public IBrush AccentSuccess { get; }
    public IBrush AccentDanger { get; }
    public IBrush AccentWarning { get; }
    public IBrush BorderBrush { get; }
    public IBrush ButtonBg { get; }
    public IBrush ButtonHover { get; }

    public DesktopTheme(ThemePalette palette)
    {
        Palette = palette;
        BgWindow = BrushOf(palette.BgWindowHex);
        BgPanel = BrushOf(palette.BgPanelHex);
        BgSubPanel = BrushOf(palette.BgSubPanelHex);
        BgPaneBanner = BrushOf(palette.BgPaneBannerHex);
        BgInput = BrushOf(palette.BgInputHex);
        BgList = BrushOf(palette.BgListHex);
        TextPrimary = BrushOf(palette.TextPrimaryHex);
        TextSecondary = BrushOf(palette.TextSecondaryHex);
        AccentPrimary = BrushOf(palette.AccentPrimaryHex);
        AccentSuccess = BrushOf(palette.AccentSuccessHex);
        AccentDanger = BrushOf(palette.AccentDangerHex);
        AccentWarning = BrushOf(palette.AccentWarningHex);
        BorderBrush = BrushOf(palette.BorderColorHex);
        ButtonBg = BrushOf(palette.ButtonBgHex);
        ButtonHover = BrushOf(palette.ButtonHoverHex);
    }

    public static DesktopTheme FromName(string? name) => new(ThemePalette.FromName(name));

    public static IBrush BrushOf(string hex) => new SolidColorBrush(Color.Parse(hex));

    public void ApplyToApplication()
    {
        if (Application.Current != null)
        {
            Application.Current.RequestedThemeVariant = IsDark ? ThemeVariant.Dark : ThemeVariant.Light;
        }
    }

    public void StyleButton(Button btn, IBrush? accent = null)
    {
        btn.BorderThickness = new Thickness(1);
        btn.CornerRadius = new CornerRadius(4);
        if (accent != null && btn.IsEnabled)
        {
            btn.Background = accent;
            btn.Foreground = Brushes.White;
            btn.BorderBrush = accent;
        }
        else
        {
            btn.Background = ButtonBg;
            btn.Foreground = TextPrimary;
            btn.BorderBrush = BorderBrush;
        }
    }
}
