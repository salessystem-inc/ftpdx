using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;

namespace FTPDX.Desktop;

internal sealed record ProtocolAdvancedOptions(
    string SftpPrivateKeyPath,
    string WebDavBasePath,
    string S3Bucket,
    string S3Region,
    bool S3ForcePathStyle,
    bool S3UseHttp,
    string S3SessionToken);

internal sealed record RemoteArchiveDialogResult(RemoteOldFileArchiveMode Mode, string TrashDir);
internal sealed record IniImportDialogOptions(bool ReplaceAll, bool IncludeGroupPrefix, string MasterPassword);
internal sealed record IniExportDialogOptions(bool IncludePasswords, string MasterPassword, bool AllowDefaultWeakKey);
internal sealed record PreviewJobDisplayRow(string Action, string Src, string Dst, string Size);

internal static class DesktopBranding
{
    public static WindowIcon? LoadWindowIcon()
    {
        try
        {
            var asm = typeof(DesktopBranding).Assembly;
            using var s = asm.GetManifestResourceStream("FTPDX.Desktop.assets.logo_icon.png")
                       ?? asm.GetManifestResourceStream("FTPDX.Desktop.assets.favicon.ico");
            if (s != null) return new WindowIcon(s);
        }
        catch { }
        return null;
    }

    public static Bitmap? LoadLogoBitmap(bool isDark)
    {
        string resName = isDark
            ? "FTPDX.Desktop.assets.logo_darkmode.png"
            : "FTPDX.Desktop.assets.logo_lightmode.png";
        try
        {
            using var s = typeof(DesktopBranding).Assembly.GetManifestResourceStream(resName);
            if (s != null) return new Bitmap(s);
        }
        catch { }
        return null;
    }
}

internal static class DesktopDialogs
{
    private static string T(string key) => LocalizationManager.T(key);
    private static string T(string key, params object[] args) => LocalizationManager.T(key, args);

    private static (DialogLayoutBounds Bounds, DialogMonitorSignature Signature, PixelRect WorkArea, double Scaling)
        ComputeScreenClampedBoundsDetailed(
            Window? referenceWindow,
            double desiredWidth,
            double desiredHeight,
            double desiredMinWidth,
            double desiredMinHeight)
    {
        var wa = new PixelRect(0, 0, 1280, 720);
        double scaling = 1.0;
        try
        {
            var screen = referenceWindow?.Screens?.ScreenFromWindow(referenceWindow)
                         ?? referenceWindow?.Screens?.Primary;
            if (screen != null && screen.WorkingArea.Width > 0 && screen.WorkingArea.Height > 0)
            {
                wa = screen.WorkingArea;
                scaling = screen.Scaling > 0.1 ? screen.Scaling : 1.0;
            }
        }
        catch { }

        var bounds = DialogLayoutPolicy.ComputeAvaloniaLogicalBounds(
            desiredLogicalWidth: desiredWidth,
            desiredLogicalHeight: desiredHeight,
            desiredMinLogicalWidth: desiredMinWidth,
            desiredMinLogicalHeight: desiredMinHeight,
            physicalWorkAreaWidth: wa.Width,
            physicalWorkAreaHeight: wa.Height,
            scaling: scaling);
        var sig = new DialogMonitorSignature(wa.X, wa.Y, wa.Width, wa.Height, (int)Math.Round(scaling * 100.0));
        return (bounds, sig, wa, scaling);
    }

    private static Window CreateBaseDialog(
        string title,
        double width,
        double height,
        DesktopTheme theme,
        bool resizable = true,
        Window? owner = null,
        double? minWidth = null,
        double? minHeight = null)
    {
        double reqMinW = minWidth ?? Math.Min(width, 360);
        double reqMinH = minHeight ?? Math.Min(height, 180);
        var (initBounds, initSig, _, _) = ComputeScreenClampedBoundsDetailed(owner, width, height, reqMinW, reqMinH);
        var w = new Window
        {
            Title = title,
            Width = initBounds.Width,
            Height = initBounds.Height,
            MinWidth = initBounds.MinWidth,
            MinHeight = initBounds.MinHeight,
            MaxWidth = initBounds.MaxWidth,
            MaxHeight = initBounds.MaxHeight,
            CanResize = resizable,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = theme.BgPanel,
            Foreground = theme.TextPrimary
        };

        // v2.6.35 (P2-02): 初回表示・DPI/Scaling 変更だけでなく、同一 DPI の別解像度モニターへの移動
        // (PositionChanged) やディスプレイ構成変更 (Screens.Changed) でも作業領域が変化した場合のみ
        // 再帰ガード付きで安全に縮小・位置クランプする。
        DialogMonitorSignature? lastMonitorSig = initSig;
        bool isClamping = false;
        void ReclampIfMonitorChanged(bool force)
        {
            if (isClamping) return;
            var (bounds, curSig, wa, scaling) = ComputeScreenClampedBoundsDetailed(w, width, height, reqMinW, reqMinH);
            if (!force && !DialogLayoutPolicy.HasMonitorOrWorkAreaChanged(lastMonitorSig, curSig))
            {
                return;
            }
            isClamping = true;
            try
            {
                lastMonitorSig = curSig;
                w.MaxWidth = bounds.MaxWidth;
                w.MaxHeight = bounds.MaxHeight;
                w.MinWidth = bounds.MinWidth;
                w.MinHeight = bounds.MinHeight;
                if (double.IsNaN(w.Width) || w.Width > bounds.MaxWidth) w.Width = bounds.Width;
                if (double.IsNaN(w.Height) || w.Height > bounds.MaxHeight) w.Height = bounds.Height;
                if (w.Width < bounds.MinWidth) w.Width = bounds.MinWidth;
                if (w.Height < bounds.MinHeight) w.Height = bounds.MinHeight;

                int physW = (int)Math.Ceiling((double.IsNaN(w.Width) ? bounds.Width : w.Width) * scaling);
                int physH = (int)Math.Ceiling((double.IsNaN(w.Height) ? bounds.Height : w.Height) * scaling);
                int maxX = Math.Max(wa.X, wa.Right - physW);
                int maxY = Math.Max(wa.Y, wa.Bottom - physH);
                int clampedX = Math.Clamp(w.Position.X, wa.X, maxX);
                int clampedY = Math.Clamp(w.Position.Y, wa.Y, maxY);
                if (clampedX != w.Position.X || clampedY != w.Position.Y)
                {
                    w.Position = new PixelPoint(clampedX, clampedY);
                }
            }
            finally
            {
                isClamping = false;
            }
        }

        EventHandler onScreensChanged = (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() => ReclampIfMonitorChanged(force: true));
        w.Opened += (_, _) =>
        {
            ReclampIfMonitorChanged(force: true);
            try { if (w.Screens != null) w.Screens.Changed += onScreensChanged; } catch { }
        };
        w.ScalingChanged += (_, _) => ReclampIfMonitorChanged(force: true);
        w.PositionChanged += (_, _) => ReclampIfMonitorChanged(force: false);
        w.Closed += (_, _) =>
        {
            try { if (w.Screens != null) w.Screens.Changed -= onScreensChanged; } catch { }
        };

        var icon = DesktopBranding.LoadWindowIcon();
        if (icon != null) w.Icon = icon;
        return w;
    }

    private static Button MakeButton(string text, DesktopTheme theme, IBrush? accent = null, double minWidth = 84)
    {
        var btn = new Button
        {
            Content = new TextBlock
            {
                Text = text,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center
            },
            MinWidth = minWidth,
            Padding = new Thickness(12, 6),
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        theme.StyleButton(btn, accent);
        return btn;
    }

    /// <summary>
    /// v2.6.38 (P2-03): 動的に文言が変わるボタンでも MakeButton で設定した折り返し TextBlock を破壊せず
    /// 既存の TextBlock.Text を更新する共通ヘルパー。
    /// </summary>
    private static void SetButtonText(Button btn, string text)
    {
        if (btn.Content is TextBlock tb)
        {
            tb.Text = text;
            tb.TextWrapping = TextWrapping.Wrap;
            return;
        }
        btn.Content = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center
        };
    }

    private static ScrollViewer WrapHeaderInBoundedScroll(Control content, double maxHeight, Thickness? margin = null)
        => new()
        {
            Content = content,
            MaxHeight = maxHeight,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = margin ?? default
        };

    private static WrapPanel CreateFooterButtonWrap(params Button[] buttons)
    {
        var wrap = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };
        foreach (var b in buttons)
        {
            b.Margin = new Thickness(8, 0, 0, 6);
            wrap.Children.Add(b);
        }
        return wrap;
    }

    private static CheckBox MakeWrapCheckBox(
        string text,
        bool isChecked = false,
        bool isEnabled = true,
        IBrush? foreground = null,
        Thickness? margin = null)
    {
        var tb = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap
        };
        if (foreground != null) tb.Foreground = foreground;
        var chk = new CheckBox
        {
            Content = tb,
            IsChecked = isChecked,
            IsEnabled = isEnabled
        };
        if (margin.HasValue) chk.Margin = margin.Value;
        return chk;
    }

    private static RadioButton MakeWrapRadioButton(
        string groupName,
        string text,
        bool isChecked = false,
        bool isEnabled = true)
        => new()
        {
            GroupName = groupName,
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
            IsChecked = isChecked,
            IsEnabled = isEnabled
        };

    private static SelectableTextBlock MakeSelectableWrappedText(
        string text,
        IBrush? foreground = null,
        FontWeight? fontWeight = null,
        double? fontSize = null)
    {
        var tb = new SelectableTextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap
        };
        if (foreground != null) tb.Foreground = foreground;
        if (fontWeight.HasValue) tb.FontWeight = fontWeight.Value;
        if (fontSize.HasValue) tb.FontSize = fontSize.Value;
        return tb;
    }

    private static ScrollViewer WrapInBodyScroll(Control content)
        => new()
        {
            Content = content,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };

    public static async Task ShowBrandedInfoDialogAsync(Window owner, string title, string message, DesktopTheme theme, double width = 560, double height = 360)
    {
        using var logoBmp = DesktopBranding.LoadLogoBitmap(theme.IsDark);
        var dlg = CreateBaseDialog(title, width, height, theme, resizable: true, owner: owner);
        var root = new DockPanel { Margin = new Thickness(18) };

        if (logoBmp != null)
        {
            var logoImg = new Image
            {
                Source = logoBmp,
                Height = 48,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 0, 0, 12)
            };
            DockPanel.SetDock(logoImg, Dock.Top);
            root.Children.Add(logoImg);
        }

        var btnOk = MakeButton(T("common.ok"), theme, theme.AccentPrimary);
        btnOk.Click += (_, _) => dlg.Close(true);
        var btnPanel = CreateFooterButtonWrap(btnOk);
        DockPanel.SetDock(btnPanel, Dock.Bottom);
        root.Children.Add(btnPanel);

        var scroll = new ScrollViewer
        {
            Content = new SelectableTextBlock
            {
                Text = message,
                TextWrapping = TextWrapping.Wrap,
                Foreground = theme.TextPrimary
            }
        };
        root.Children.Add(scroll);
        dlg.Content = root;
        await dlg.ShowDialog<bool>(owner);
    }

    public static async Task ShowMessageAsync(Window owner, string title, string message, DesktopTheme theme, bool isError = false)
    {
        var dlg = CreateBaseDialog(title, 500, 240, theme, resizable: true, owner: owner);
        var root = new DockPanel { Margin = new Thickness(16) };

        var btnOk = MakeButton(T("common.ok"), theme, isError ? theme.AccentDanger : theme.AccentPrimary);
        btnOk.Click += (_, _) => dlg.Close(true);
        var btnPanel = CreateFooterButtonWrap(btnOk);
        DockPanel.SetDock(btnPanel, Dock.Bottom);
        root.Children.Add(btnPanel);

        var scroll = new ScrollViewer
        {
            Content = new SelectableTextBlock
            {
                Text = message,
                TextWrapping = TextWrapping.Wrap,
                Foreground = theme.TextPrimary
            }
        };
        root.Children.Add(scroll);
        dlg.Content = root;
        await dlg.ShowDialog<bool>(owner);
    }

    public static async Task<bool> ShowConfirmAsync(Window owner, string title, string message, DesktopTheme theme, bool dangerAccent = false)
    {
        var dlg = CreateBaseDialog(title, 520, 260, theme, resizable: true, owner: owner);
        var root = new DockPanel { Margin = new Thickness(16) };

        var btnCancel = MakeButton(T("common.cancel"), theme);
        var btnOk = MakeButton(T("common.ok"), theme, dangerAccent ? theme.AccentDanger : theme.AccentPrimary);
        btnCancel.Click += (_, _) => dlg.Close(false);
        btnOk.Click += (_, _) => dlg.Close(true);
        var btnPanel = CreateFooterButtonWrap(btnCancel, btnOk);
        DockPanel.SetDock(btnPanel, Dock.Bottom);
        root.Children.Add(btnPanel);

        var scroll = new ScrollViewer
        {
            Content = new SelectableTextBlock
            {
                Text = message,
                TextWrapping = TextWrapping.Wrap,
                Foreground = theme.TextPrimary
            }
        };
        root.Children.Add(scroll);
        dlg.Content = root;
        return await dlg.ShowDialog<bool>(owner);
    }

    public static async Task<string?> ShowInputAsync(Window owner, string title, string prompt, string defaultValue, DesktopTheme theme, bool isPassword = false)
    {
        var dlg = CreateBaseDialog(title, 500, 230, theme, resizable: true, owner: owner, minWidth: 340, minHeight: 190);
        var root = new DockPanel { Margin = new Thickness(16) };

        var txt = new TextBox
        {
            Text = defaultValue,
            Background = theme.BgInput,
            Foreground = theme.TextPrimary
        };
        if (isPassword) txt.PasswordChar = '●';

        var btnCancel = MakeButton(T("common.cancel"), theme);
        var btnOk = MakeButton(T("common.ok"), theme, theme.AccentPrimary);
        btnCancel.Click += (_, _) => dlg.Close(null);
        btnOk.Click += (_, _) => dlg.Close(txt.Text ?? "");
        var btnPanel = CreateFooterButtonWrap(btnCancel, btnOk);
        DockPanel.SetDock(btnPanel, Dock.Bottom);
        root.Children.Add(btnPanel);

        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(MakeSelectableWrappedText(prompt, theme.TextPrimary));
        body.Children.Add(txt);
        root.Children.Add(WrapInBodyScroll(body));

        dlg.Content = root;
        return await dlg.ShowDialog<string?>(owner);
    }

    public static async Task<ProtocolAdvancedOptions?> ShowProtocolAdvancedDialogAsync(
        Window owner,
        EncryptionOption protocol,
        ProtocolAdvancedOptions current,
        DesktopTheme theme)
    {
        var dlg = CreateBaseDialog($"{protocol} — {T("action.remote_archive_settings").TrimEnd('.')}", 560, 440, theme, resizable: true, owner: owner);
        var root = new DockPanel { Margin = new Thickness(16) };

        var btnCancel = MakeButton(T("common.cancel"), theme);
        var btnOk = MakeButton(T("common.ok"), theme, theme.AccentPrimary);
        var btnPanel = CreateFooterButtonWrap(btnCancel, btnOk);
        DockPanel.SetDock(btnPanel, Dock.Bottom);
        root.Children.Add(btnPanel);

        var form = new StackPanel { Spacing = 10 };

        // SFTP section
        var txtSftpKey = new TextBox { Text = current.SftpPrivateKeyPath, Watermark = T("proto.sftp_key_ph") };
        var btnBrowseKey = MakeButton(T("proto.sftp_key_browse"), theme, minWidth: 74);
        var btnClearKey = MakeButton(T("proto.sftp_key_clear"), theme, minWidth: 68);
        btnBrowseKey.Click += async (_, _) =>
        {
            var top = TopLevel.GetTopLevel(dlg);
            if (top?.StorageProvider == null) return;
            var picked = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = T("proto.sftp_key_browse_title"),
                AllowMultiple = false
            });
            string? path = picked.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path)) txtSftpKey.Text = path;
        };
        btnClearKey.Click += (_, _) => txtSftpKey.Text = "";

        // v2.6.38 (P2-03): 狭幅時に入力欄が補助ボタンに圧迫されないよう全幅 TextBox＋折り返し WrapPanel ボタンへ再配置
        txtSftpKey.HorizontalAlignment = HorizontalAlignment.Stretch;
        btnBrowseKey.Margin = new Thickness(0, 4, 8, 2);
        btnClearKey.Margin = new Thickness(0, 4, 0, 2);
        var sftpBtnWrap = new WrapPanel { Orientation = Orientation.Horizontal };
        sftpBtnWrap.Children.Add(btnBrowseKey);
        sftpBtnWrap.Children.Add(btnClearKey);

        form.Children.Add(new TextBlock { Text = T("proto.sftp_key_label"), FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        form.Children.Add(txtSftpKey);
        form.Children.Add(sftpBtnWrap);

        // WebDAV section
        var txtWebDavBase = new TextBox { Text = string.IsNullOrWhiteSpace(current.WebDavBasePath) ? "/" : current.WebDavBasePath, Watermark = T("proto.webdav_base_ph") };
        form.Children.Add(new TextBlock { Text = T("proto.webdav_base_label") + " " + T("proto.webdav_hint"), FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        form.Children.Add(txtWebDavBase);

        // S3 section
        var txtS3Bucket = new TextBox { Text = current.S3Bucket, Watermark = T("proto.s3_bucket_ph") };
        var txtS3Region = new TextBox { Text = string.IsNullOrWhiteSpace(current.S3Region) ? "ap-northeast-1" : current.S3Region };
        var txtS3Token = new TextBox { Text = current.S3SessionToken, Watermark = T("proto.s3_token_ph"), PasswordChar = '●' };
        var chkPathStyle = MakeWrapCheckBox(T("proto.s3_path_style"), isChecked: current.S3ForcePathStyle, margin: new Thickness(0, 0, 14, 4));
        var chkS3Http = MakeWrapCheckBox(T("proto.s3_use_http"), isChecked: current.S3UseHttp, margin: new Thickness(0, 0, 14, 4));

        form.Children.Add(new TextBlock { Text = T("proto.s3_bucket_label"), FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        form.Children.Add(txtS3Bucket);
        form.Children.Add(new TextBlock { Text = T("proto.s3_region_label"), FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        form.Children.Add(txtS3Region);
        form.Children.Add(new TextBlock { Text = T("proto.s3_token_label"), FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        form.Children.Add(txtS3Token);
        var s3Flags = new WrapPanel { Orientation = Orientation.Horizontal };
        s3Flags.Children.Add(chkPathStyle);
        s3Flags.Children.Add(chkS3Http);
        form.Children.Add(s3Flags);

        root.Children.Add(WrapInBodyScroll(form));

        btnCancel.Click += (_, _) => dlg.Close(null);
        btnOk.Click += (_, _) => dlg.Close(new ProtocolAdvancedOptions(
            SftpPrivateKeyPath: (txtSftpKey.Text ?? "").Trim(),
            WebDavBasePath: WebDavRemoteStorageClient.NormalizeWebDavBasePathUserInput(txtWebDavBase.Text),
            S3Bucket: (txtS3Bucket.Text ?? "").Trim(),
            S3Region: string.IsNullOrWhiteSpace(txtS3Region.Text) ? "ap-northeast-1" : txtS3Region.Text.Trim(),
            S3ForcePathStyle: chkPathStyle.IsChecked == true,
            S3UseHttp: chkS3Http.IsChecked == true,
            S3SessionToken: (txtS3Token.Text ?? "").Trim()));

        dlg.Content = root;
        return await dlg.ShowDialog<ProtocolAdvancedOptions?>(owner);
    }

    public static async Task<bool> ShowSftpHostKeyPromptAsync(Window owner, SftpHostKeyPromptInfo promptInfo, DesktopTheme theme)
    {
        string body = T("sftp.hostkey_confirm_body", promptInfo.Host, promptInfo.Port, promptInfo.Algorithm, promptInfo.FingerprintSha256);
        return await ShowConfirmAsync(owner, T("sftp.hostkey_confirm_title"), body, theme, dangerAccent: false);
    }

    public static async Task ShowSftpKnownHostsDialogAsync(Window owner, DesktopTheme theme)
    {
        var dlg = CreateBaseDialog(T("sftp.known_hosts_title"), 720, 440, theme, resizable: true, owner: owner);
        var root = new DockPanel { Margin = new Thickness(14) };

        var lblDesc = new TextBlock
        {
            Text = T("sftp.known_hosts_desc"),
            TextWrapping = TextWrapping.Wrap,
            Foreground = theme.TextSecondary,
            Margin = new Thickness(0, 0, 0, 10)
        };
        DockPanel.SetDock(lblDesc, Dock.Top);
        root.Children.Add(lblDesc);

        var items = new ObservableCollection<SftpKnownHostEntry>();
        void Reload()
        {
            items.Clear();
            try
            {
                foreach (var entry in SftpKnownHostsStore.GetAll()) items.Add(entry);
            }
            catch
            {
            }
        }
        Reload();

        var listBox = new ListBox
        {
            ItemsSource = items,
            Background = theme.BgList,
            BorderBrush = theme.BorderBrush,
            BorderThickness = new Thickness(1),
            ItemTemplate = new FuncDataTemplate<SftpKnownHostEntry>((e, _) =>
            {
                if (e == null) return new TextBlock();
                var g = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("180,60,120,*") };
                var c0 = new TextBlock { Text = e.Host, TextTrimming = TextTrimming.CharacterEllipsis };
                var c1 = new TextBlock { Text = e.Port.ToString(), Margin = new Thickness(6, 0) };
                var c2 = new TextBlock { Text = e.Algorithm, Margin = new Thickness(6, 0), TextTrimming = TextTrimming.CharacterEllipsis };
                var c3 = new TextBlock { Text = e.FingerprintSha256, Margin = new Thickness(6, 0), TextTrimming = TextTrimming.CharacterEllipsis };
                Grid.SetColumn(c0, 0); Grid.SetColumn(c1, 1); Grid.SetColumn(c2, 2); Grid.SetColumn(c3, 3);
                g.Children.Add(c0); g.Children.Add(c1); g.Children.Add(c2); g.Children.Add(c3);
                return g;
            })
        };

        var btnRemove = MakeButton(T("sftp.known_hosts_remove"), theme, theme.AccentDanger);
        var btnClose = MakeButton(T("common.close"), theme);
        btnRemove.Click += async (_, _) =>
        {
            if (listBox.SelectedItem is not SftpKnownHostEntry sel) return;
            bool ok = await ShowConfirmAsync(dlg, T("sftp.known_hosts_title"), T("sftp.known_hosts_remove_confirm", sel.Host, sel.Port), theme, dangerAccent: true);
            if (!ok) return;
            SftpKnownHostsStore.Remove(sel.Host, sel.Port);
            Reload();
        };
        btnClose.Click += (_, _) => dlg.Close(true);
        var btnPanel = CreateFooterButtonWrap(btnRemove, btnClose);
        DockPanel.SetDock(btnPanel, Dock.Bottom);
        root.Children.Add(btnPanel);
        root.Children.Add(listBox);

        dlg.Content = root;
        await dlg.ShowDialog<bool>(owner);
    }

    public static async Task<UploadOverwriteDecision> ShowUploadOverwriteDialogAsync(Window owner, UploadOverwritePromptInfo info, DesktopTheme theme, ActiveServerContext? serverContext = null)
    {
        var dlg = CreateBaseDialog(T("overwrite.title"), 620, 380, theme, resizable: true, owner: owner, minWidth: 400, minHeight: 260);
        var root = new DockPanel { Margin = new Thickness(16) };

        var btnOverwrite = MakeButton(T("overwrite.btn_overwrite"), theme, theme.AccentWarning);
        var btnSkip = MakeButton(T("overwrite.btn_skip"), theme);
        var btnSkipAll = MakeButton(T("overwrite.btn_skip_all"), theme);
        var btnCancel = MakeButton(T("overwrite.btn_cancel"), theme, theme.AccentDanger);
        var btnPanel = CreateFooterButtonWrap(btnOverwrite, btnSkip, btnSkipAll, btnCancel);
        DockPanel.SetDock(btnPanel, Dock.Bottom);
        root.Children.Add(btnPanel);

        var chkAlways = MakeWrapCheckBox(T("overwrite.always_check"), isChecked: false, margin: new Thickness(0, 8, 0, 0));

        string remSizeText = info.RemoteSize >= 0 ? ThemePalette.FormatBytes(info.RemoteSize) : T("overwrite.unknown");
        string remModText = FtpTransferEngine.FormatRemoteModifiedForLocalDisplay(info.RemoteModified, T("overwrite.unknown"));

        var content = new StackPanel { Spacing = 6 };
        content.Children.Add(new TextBlock { Text = T("overwrite.header"), FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap });
        if (serverContext != null)
        {
            IBrush envFg = ServerProtectionHelper.IsValidHexColor(serverContext.AccentColorHex)
                ? new SolidColorBrush(Color.Parse(serverContext.AccentColorHex))
                : theme.AccentPrimary;
            content.Children.Add(MakeSelectableWrappedText(ServerProtectionHelper.FormatSessionBadgeText(serverContext, T), envFg, FontWeight.Bold));
        }
        content.Children.Add(MakeSelectableWrappedText(T("overwrite.remote_path", info.RemotePath), theme.TextPrimary, FontWeight.SemiBold));
        content.Children.Add(new TextBlock { Text = T("overwrite.local_info", ThemePalette.FormatBytes(info.LocalSize), info.LocalModified.ToString("yyyy-MM-dd HH:mm:ss")), Foreground = theme.TextSecondary, TextWrapping = TextWrapping.Wrap });
        content.Children.Add(new TextBlock { Text = T("overwrite.remote_info", remSizeText, remModText), Foreground = theme.TextSecondary, TextWrapping = TextWrapping.Wrap });
        if (info.MetadataUnavailableWarning)
        {
            content.Children.Add(MakeSelectableWrappedText(T("overwrite.no_metadata_warn"), theme.AccentWarning, fontSize: 11));
        }
        content.Children.Add(chkAlways);
        content.Children.Add(new TextBlock { Text = T("overwrite.always_hint"), FontSize = 11, Foreground = theme.TextSecondary, TextWrapping = TextWrapping.Wrap });
        root.Children.Add(WrapInBodyScroll(content));

        btnOverwrite.Click += (_, _) => dlg.Close(chkAlways.IsChecked == true ? UploadOverwriteDecision.OverwriteAlways : UploadOverwriteDecision.OverwriteOnce);
        btnSkip.Click += (_, _) => dlg.Close(UploadOverwriteDecision.SkipOnce);
        btnSkipAll.Click += (_, _) => dlg.Close(UploadOverwriteDecision.SkipAll);
        btnCancel.Click += (_, _) => dlg.Close(UploadOverwriteDecision.CancelTransfer);

        dlg.Content = root;
        var result = await dlg.ShowDialog<UploadOverwriteDecision?>(owner);
        return result ?? UploadOverwriteDecision.CancelTransfer;
    }

    public static async Task<bool> ShowTransferPreviewDialogAsync(
        Window owner,
        TransferPreviewResult preview,
        bool skipSameSize,
        FtpConnectionInfo? activeConn,
        DesktopTheme theme,
        ActiveServerContext? serverContext = null)
    {
        var dlg = CreateBaseDialog(
            preview.IsUpload ? T("preview.title_upload") : T("preview.title_download"),
            900,
            600,
            theme,
            resizable: true,
            owner: owner);

        var root = new DockPanel { Margin = new Thickness(14) };

        string filterLine = !string.IsNullOrEmpty(preview.FilterSummary) ? T("preview.filter_line", preview.FilterSummary) : "";
        string scanWarn = preview.ScanErrorCount > 0 ? T("preview.scan_errors", preview.ScanErrorCount) : "";
        int toDownloadCount = Math.Max(0, preview.TotalFiles - preview.SkipCount);
        string envPrefix = serverContext != null ? $"[{ServerProtectionHelper.FormatSessionBadgeText(serverContext, T)}]\n" : "";
        string hiddenNote = preview.HiddenFileCount > 0 ? T("preview.hidden_notice", preview.HiddenFileCount) : "";
        string summaryText = envPrefix + (preview.IsUpload
            ? T("preview.summary_upload", preview.DestinationRoot, preview.TopEntries.Count, preview.TotalFiles, ThemePalette.FormatBytes(preview.TotalBytes)) + hiddenNote + scanWarn
            : T("preview.summary_download", preview.DestinationRoot, filterLine, preview.TopEntries.Count, preview.TotalFiles, toDownloadCount, preview.SkipCount, ThemePalette.FormatBytes(preview.TotalBytes)) + hiddenNote + scanWarn);

        // v2.6.38 (P2-02): 長い転送先パス・フィルタ情報でも一覧・ボタンを圧迫しない上限高さ付きスクロールヘッダー
        var summaryScroll = WrapHeaderInBoundedScroll(
            MakeSelectableWrappedText(summaryText, theme.TextPrimary),
            maxHeight: 104,
            margin: new Thickness(0, 0, 0, 8));
        DockPanel.SetDock(summaryScroll, Dock.Top);
        root.Children.Add(summaryScroll);

        var btnClose = MakeButton(T("preview.btn_close"), theme);
        var btnRun = MakeButton(
            preview.IsUpload ? T("preview.btn_run_upload") : T("preview.btn_run_download"),
            theme,
            preview.IsUpload ? theme.AccentPrimary : theme.AccentSuccess);
        btnRun.IsEnabled = preview.Jobs.Count > 0;
        btnClose.Click += (_, _) => dlg.Close(false);
        btnRun.Click += (_, _) => dlg.Close(true);
        var btnPanel = CreateFooterButtonWrap(btnClose, btnRun);
        DockPanel.SetDock(btnPanel, Dock.Bottom);
        root.Children.Add(btnPanel);

        var topList = new ListBox
        {
            ItemsSource = preview.TopEntries,
            Background = theme.BgList,
            ItemTemplate = new FuncDataTemplate<PreviewTopEntry>((e, _) =>
            {
                if (e == null) return new TextBlock();
                var g = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("220,70,70,70,100,*") };
                var c0 = new TextBlock { Text = (e.IsDirectory ? "📁 " : "📄 ") + e.TopName, TextTrimming = TextTrimming.CharacterEllipsis };
                var c1 = new TextBlock { Text = e.IsDirectory ? T("type.folder") : T("type.file"), Margin = new Thickness(4, 0) };
                var c2 = new TextBlock { Text = e.FileCount.ToString("N0"), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(4, 0) };
                var c3 = new TextBlock { Text = e.SkipCount.ToString("N0"), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(4, 0) };
                var c4 = new TextBlock { Text = ThemePalette.FormatBytes(e.TotalBytes), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(4, 0) };
                var c5 = new TextBlock { Text = e.DestPath, Margin = new Thickness(6, 0), TextTrimming = TextTrimming.CharacterEllipsis, Foreground = theme.TextSecondary };
                Grid.SetColumn(c0, 0); Grid.SetColumn(c1, 1); Grid.SetColumn(c2, 2); Grid.SetColumn(c3, 3); Grid.SetColumn(c4, 4); Grid.SetColumn(c5, 5);
                g.Children.Add(c0); g.Children.Add(c1); g.Children.Add(c2); g.Children.Add(c3); g.Children.Add(c4); g.Children.Add(c5);
                return g;
            })
        };

        const int maxDisplay = 5000;
        DownloadOwnershipIndex? ownershipIndex = null;
        if (!preview.IsUpload && skipSameSize)
        {
            try { ownershipIndex = DownloadPathOwnershipMap.LoadSnapshotIndexStrict(); } catch { }
        }
        string resKey = !string.IsNullOrWhiteSpace(preview.ResourceKey)
            ? preview.ResourceKey
            : (activeConn != null ? FtpTransferEngine.BuildResourceKey(activeConn) : "");

        var jobRows = preview.Jobs.Take(maxDisplay).Select(j =>
        {
            string? canonRem = !j.IsUpload && activeConn != null
                ? FtpTransferEngine.ToCanonicalRemotePath(activeConn, j.RemotePath)
                : null;
            string act = j.IsUpload
                ? T("preview.act_upload")
                : (FtpTransferEngine.IsSameSizeLocalFile(j, skipSameSize, resKey, ownershipIndex, canonRem) ? T("preview.act_skip") : T("preview.act_download"));
            return new PreviewJobDisplayRow(
                act,
                j.IsUpload ? j.LocalPath : j.RemotePath,
                j.IsUpload ? j.RemotePath : j.LocalPath,
                ThemePalette.FormatBytes(j.Size));
        }).ToList();

        var filesList = new ListBox
        {
            ItemsSource = jobRows,
            Background = theme.BgList,
            ItemTemplate = new FuncDataTemplate<PreviewJobDisplayRow>((r, _) =>
            {
                if (r == null) return new TextBlock();
                var g = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("95,*,*,90") };
                var c0 = new TextBlock { Text = r.Action, FontWeight = FontWeight.SemiBold };
                var c1 = new TextBlock { Text = r.Src, Margin = new Thickness(6, 0), TextTrimming = TextTrimming.CharacterEllipsis };
                var c2 = new TextBlock { Text = r.Dst, Margin = new Thickness(6, 0), TextTrimming = TextTrimming.CharacterEllipsis, Foreground = theme.TextSecondary };
                var c3 = new TextBlock { Text = r.Size, HorizontalAlignment = HorizontalAlignment.Right };
                Grid.SetColumn(c0, 0); Grid.SetColumn(c1, 1); Grid.SetColumn(c2, 2); Grid.SetColumn(c3, 3);
                g.Children.Add(c0); g.Children.Add(c1); g.Children.Add(c2); g.Children.Add(c3);
                return g;
            })
        };

        // v2.6.38 (P2-03): 狭幅・高DPI環境でも長いパス全文を確認・コピーできるよう横スクロールと選択行全文欄を提供
        ScrollViewer.SetHorizontalScrollBarVisibility(topList, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollBarVisibility(filesList, ScrollBarVisibility.Auto);

        var lblSelectedPreviewDetail = MakeSelectableWrappedText("", theme.TextSecondary, fontSize: 11);
        var previewDetailBorder = new Border
        {
            Background = theme.BgSubPanel,
            BorderBrush = theme.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 5),
            Margin = new Thickness(0, 6, 0, 0),
            IsVisible = false,
            Child = WrapHeaderInBoundedScroll(lblSelectedPreviewDetail, maxHeight: 54)
        };
        var tabTopItem = new TabItem { Header = T("preview.tab_top", preview.TopEntries.Count), Content = topList };
        var tabFilesItem = new TabItem { Header = T("preview.tab_files", preview.Jobs.Count), Content = filesList };
        var tabs = new TabControl();
        tabs.Items.Add(tabTopItem);
        tabs.Items.Add(tabFilesItem);

        // v2.6.41 (P2-03): アクティブタブと選択状態を一元同期し、選択解除やタブ切替時に古い詳細が残らないようにする。
        void SyncPreviewSelectedDetail()
        {
            string? detail = null;
            if (ReferenceEquals(tabs.SelectedItem, tabFilesItem))
            {
                if (filesList.SelectedItem is PreviewJobDisplayRow jr)
                    detail = $"[{jr.Action}] {jr.Src} -> {jr.Dst} ({jr.Size})";
            }
            else
            {
                if (topList.SelectedItem is PreviewTopEntry te)
                    detail = $"{te.TopName} -> {te.DestPath} ({te.FileCount:N0} files / {ThemePalette.FormatBytes(te.TotalBytes)})";
            }
            var (visible, text) = RecoveryAndDetailLayoutHelper.ResolveDetailStripState(detail);
            lblSelectedPreviewDetail.Text = text;
            previewDetailBorder.IsVisible = visible;
        }
        topList.SelectionChanged += (_, _) => SyncPreviewSelectedDetail();
        filesList.SelectionChanged += (_, _) => SyncPreviewSelectedDetail();
        tabs.SelectionChanged += (_, _) => SyncPreviewSelectedDetail();
        SyncPreviewSelectedDetail();

        DockPanel.SetDock(previewDetailBorder, Dock.Bottom);
        root.Children.Add(previewDetailBorder);
        root.Children.Add(tabs);

        dlg.Content = root;
        return await dlg.ShowDialog<bool>(owner);
    }

    public static async Task<RemoteArchiveDialogResult?> ShowRemoteArchiveSettingsDialogAsync(
        Window owner,
        RemoteOldFileArchiveMode currentMode,
        string currentTrashDir,
        DesktopTheme theme)
    {
        var dlg = CreateBaseDialog(T("remote_archive.dlg_title"), 600, 410, theme, resizable: true, owner: owner);
        var root = new DockPanel { Margin = new Thickness(16) };

        var btnReset = MakeButton(T("remote_archive.reset_default"), theme);
        var btnCancel = MakeButton(T("common.cancel"), theme);
        var btnOk = MakeButton(T("common.ok"), theme, theme.AccentPrimary);
        var btnPanel = CreateFooterButtonWrap(btnReset, btnCancel, btnOk);
        DockPanel.SetDock(btnPanel, Dock.Bottom);
        root.Children.Add(btnPanel);

        var rbOff = MakeWrapRadioButton("ArchiveMode", T("remote_archive.radio_off"), isChecked: currentMode == RemoteOldFileArchiveMode.Off);
        var rbRename = MakeWrapRadioButton("ArchiveMode", T("remote_archive.radio_rename"), isChecked: currentMode == RemoteOldFileArchiveMode.RenameInPlace);
        var rbTrash = MakeWrapRadioButton("ArchiveMode", T("remote_archive.radio_trash"), isChecked: currentMode == RemoteOldFileArchiveMode.MoveToTrashDir);
        var txtTrash = new TextBox
        {
            Text = string.IsNullOrWhiteSpace(currentTrashDir) ? FtpTransferEngine.DefaultRemoteArchiveTrashDir : currentTrashDir,
            Watermark = T("action.remote_archive_trash_ph"),
            IsEnabled = currentMode == RemoteOldFileArchiveMode.MoveToTrashDir
        };
        rbTrash.IsCheckedChanged += (_, _) => txtTrash.IsEnabled = rbTrash.IsChecked == true;
        rbOff.IsCheckedChanged += (_, _) => txtTrash.IsEnabled = rbTrash.IsChecked == true;
        rbRename.IsCheckedChanged += (_, _) => txtTrash.IsEnabled = rbTrash.IsChecked == true;

        btnReset.Click += (_, _) =>
        {
            rbOff.IsChecked = true;
            txtTrash.Text = FtpTransferEngine.DefaultRemoteArchiveTrashDir;
        };

        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(new TextBlock { Text = T("remote_archive.dlg_desc"), TextWrapping = TextWrapping.Wrap });
        body.Children.Add(rbOff);
        body.Children.Add(rbRename);
        body.Children.Add(rbTrash);
        body.Children.Add(new TextBlock { Text = T("remote_archive.trash_dir_label"), FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 6, 0, 0) });
        body.Children.Add(txtTrash);
        body.Children.Add(new TextBlock { Text = T("remote_archive.security_tip"), FontSize = 11, Foreground = theme.AccentWarning, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        root.Children.Add(WrapInBodyScroll(body));

        btnCancel.Click += (_, _) => dlg.Close(null);
        btnOk.Click += async (_, _) =>
        {
            var mode = rbRename.IsChecked == true
                ? RemoteOldFileArchiveMode.RenameInPlace
                : (rbTrash.IsChecked == true ? RemoteOldFileArchiveMode.MoveToTrashDir : RemoteOldFileArchiveMode.Off);
            string trash = (txtTrash.Text ?? "").Trim();
            if (mode == RemoteOldFileArchiveMode.MoveToTrashDir)
            {
                try
                {
                    trash = FtpTransferEngine.ValidateAndNormalizeRemoteArchiveTrashDir(trash);
                }
                catch (Exception ex)
                {
                    await ShowMessageAsync(dlg, T("remote_archive.dlg_title"), T("remote_archive.trash_invalid", ex.Message), theme, isError: true);
                    return;
                }
            }
            dlg.Close(new RemoteArchiveDialogResult(mode, string.IsNullOrWhiteSpace(trash) ? FtpTransferEngine.DefaultRemoteArchiveTrashDir : trash));
        };

        dlg.Content = root;
        return await dlg.ShowDialog<RemoteArchiveDialogResult?>(owner);
    }

    public static async Task ShowPendingRecoveryDialogAsync(
        Window owner,
        FtpTransferEngine engine,
        Action<string> log,
        DesktopTheme theme)
    {
        List<UploadJournalEntry> initialEntries;
        try
        {
            initialEntries = await engine.GetPendingRecoveryEntriesAsync();
        }
        catch (Exception ex)
        {
            await ShowMessageAsync(owner, T("recovery.title"), T("recovery.load_err", ex.Message), theme, isError: true);
            return;
        }

        if (!engine.CanOpenRecoveryOrPreservationDialog(initialEntries, out var initialRetainedHistory))
        {
            await ShowMessageAsync(owner, T("recovery.title"), T("recovery.none"), theme);
            return;
        }

        var dlg = CreateBaseDialog(T("recovery.title"), 920, 620, theme, resizable: true, owner: owner);
        var root = new DockPanel { Margin = new Thickness(14) };
        bool busy = false;

        dlg.Closing += (_, e) =>
        {
            if (busy) e.Cancel = true;
        };

        var lblDesc = MakeSelectableWrappedText(T("recovery.simple_desc"), theme.TextSecondary);
        var descScroll = WrapHeaderInBoundedScroll(lblDesc, maxHeight: 68, margin: new Thickness(0, 0, 0, 6));
        DockPanel.SetDock(descScroll, Dock.Top);
        root.Children.Add(descScroll);

        var entries = new ObservableCollection<UploadJournalEntry>(initialEntries);
        var candidates = new ObservableCollection<FtpTransferEngine.RecoveryCandidateItem>();
        var currentRetainedHistory = new List<PreservationCompletionRecord>(initialRetainedHistory);
        int currentUnverifiableHistoryCount = 0;
        var retainedRows = new ObservableCollection<(string AuxPath, string TargetPath, bool IsWebSensitive, string VerifyLabel, string CompletedAtUtc, string ManifestPath)>();
        FtpTransferEngine.RecoveryRemoteStatus? lastStatus = null;

        var lvEntries = new ListBox
        {
            ItemsSource = entries,
            MinHeight = 56,
            Background = theme.BgList,
            BorderBrush = theme.BorderBrush,
            BorderThickness = new Thickness(1),
            ItemTemplate = new FuncDataTemplate<UploadJournalEntry>((e, _) =>
            {
                if (e == null) return new TextBlock();
                var g = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("240,130,200,*") };
                bool jaUi = string.Equals(LocalizationManager.CurrentCode, "ja", StringComparison.OrdinalIgnoreCase);
                var c0 = new TextBlock { Text = e.RemotePath, TextTrimming = TextTrimming.CharacterEllipsis };
                var c1 = new TextBlock { Text = e.PendingStrictApproval ? $"{e.State} (承認待ち)" : e.State.ToString(), Margin = new Thickness(6, 0) };
                var c2 = new TextBlock { Text = $"{e.ManualReviewReasonCode}: {AutoRecovery2Classifier.DescribeManualReviewReason(e.ManualReviewReasonCode, jaUi)}", Margin = new Thickness(6, 0), TextTrimming = TextTrimming.CharacterEllipsis };
                var c3 = new TextBlock { Text = !string.IsNullOrWhiteSpace(e.ManualReviewBlockingReason) ? e.ManualReviewBlockingReason : e.Note, Margin = new Thickness(6, 0), TextTrimming = TextTrimming.CharacterEllipsis, Foreground = theme.TextSecondary };
                Grid.SetColumn(c0, 0); Grid.SetColumn(c1, 1); Grid.SetColumn(c2, 2); Grid.SetColumn(c3, 3);
                g.Children.Add(c0); g.Children.Add(c1); g.Children.Add(c2); g.Children.Add(c3);
                return g;
            })
        };
        if (entries.Count > 0) lvEntries.SelectedIndex = 0;

        var lvCandidates = new ListBox
        {
            ItemsSource = candidates,
            MinHeight = 56,
            Background = theme.BgList,
            BorderBrush = theme.BorderBrush,
            BorderThickness = new Thickness(1),
            ItemTemplate = new FuncDataTemplate<FtpTransferEngine.RecoveryCandidateItem>((c, _) =>
            {
                if (c == null) return new TextBlock();
                var g = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("70,*,120,90,150") };
                var c0 = new TextBlock { Text = c.Kind, FontWeight = FontWeight.Bold };
                var c1 = new TextBlock { Text = c.RemotePath, Margin = new Thickness(6, 0), TextTrimming = TextTrimming.CharacterEllipsis };
                var c2 = new TextBlock { Text = c.Existence.ToString(), Margin = new Thickness(6, 0) };
                var c3 = new TextBlock { Text = c.Size >= 0 ? ThemePalette.FormatBytes(c.Size) : "-", HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(6, 0) };
                var c4 = new TextBlock { Text = c.ModifiedUtc != DateTime.MinValue ? c.ModifiedUtc.ToString("yyyy-MM-dd HH:mm:ss") : "-", Margin = new Thickness(6, 0) };
                Grid.SetColumn(c0, 0); Grid.SetColumn(c1, 1); Grid.SetColumn(c2, 2); Grid.SetColumn(c3, 3); Grid.SetColumn(c4, 4);
                g.Children.Add(c0); g.Children.Add(c1); g.Children.Add(c2); g.Children.Add(c3); g.Children.Add(c4);
                return g;
            })
        };

        var lblHint = new TextBlock { Text = T("recovery.inspect_hint"), Foreground = theme.AccentWarning, Margin = new Thickness(0, 8, 0, 4), TextWrapping = TextWrapping.Wrap };

        var batchLiveStatuses = new Dictionary<string, FtpTransferEngine.RecoveryRemoteStatus>(StringComparer.Ordinal);
        var actionWrap = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        var btnAutoRecoverAll = MakeButton(T("recovery.btn_auto_recover_all"), theme, theme.AccentPrimary);
        var btnInspectAll = MakeButton(T("recovery.btn_inspect_all"), theme);
        var btnAdvancedMenu = MakeButton(T("recovery.btn_advanced_menu"), theme);
        var btnCopyAiDiag = MakeButton(T("recovery.btn_copy_ai_diag"), theme);
        var btnClose = MakeButton(T("common.close"), theme);

        // v2.3.6: 個別 7 操作を MenuFlyout へ集約し、迷わず押せる 5 ボタン構成へ簡素化
        var btnInspect = new MenuItem { Header = T("recovery.btn_inspect") };
        var btnDownload = new MenuItem { Header = T("recovery.btn_download_cand") };
        var btnKeepMain = new MenuItem { Header = T("recovery.btn_keep_main") };
        var btnRestore = new MenuItem { Header = T("recovery.btn_restore_selected") };
        var btnDeleteOne = new MenuItem { Header = T("recovery.btn_delete_selected") };
        var btnKeepAll = new MenuItem { Header = T("recovery.btn_keep_all_unlock") };
        var btnCloseGone = new MenuItem { Header = T("recovery.btn_close_all_gone") };

        var advFlyout = new MenuFlyout();
        advFlyout.Items.Add(btnInspect);
        advFlyout.Items.Add(btnDownload);
        advFlyout.Items.Add(new Separator());
        advFlyout.Items.Add(btnKeepMain);
        advFlyout.Items.Add(btnRestore);
        advFlyout.Items.Add(btnDeleteOne);
        advFlyout.Items.Add(new Separator());
        advFlyout.Items.Add(btnKeepAll);
        advFlyout.Items.Add(btnCloseGone);
        btnAdvancedMenu.Flyout = advFlyout;

        foreach (var b in new[] { btnAutoRecoverAll, btnInspectAll, btnAdvancedMenu, btnCopyAiDiag, btnClose })
        {
            b.Margin = new Thickness(0, 0, 6, 6);
            actionWrap.Children.Add(b);
        }

        Action<bool>? syncRecoveryResponsiveLayout = null;
        Action? schedulePostLayoutRecoverySync = null;
        void NotifyRecoveryTextOrVisibilityChanged()
        {
            syncRecoveryResponsiveLayout?.Invoke(false);
            schedulePostLayoutRecoverySync?.Invoke();
        }
        void UpdateHintForEntry(UploadJournalEntry? sel, FtpTransferEngine.RecoveryRemoteStatus? st)
        {
            if (sel == null)
            {
                lblHint.Text = T("recovery.none");
                NotifyRecoveryTextOrVisibilityChanged();
                return;
            }
            bool jaUi = string.Equals(LocalizationManager.CurrentCode, "ja", StringComparison.OrdinalIgnoreCase);
            string reasonDesc = AutoRecovery2Classifier.DescribeManualReviewReason(sel.ManualReviewReasonCode, jaUi);
            string priorStr = sel.PriorStateBeforeManualReview.HasValue ? $" / 元工程={sel.PriorStateBeforeManualReview.Value}" : "";
            string liveStr = st != null
                ? $"[最新状態: MAIN={st.MainExistence}, OLD={st.OldExistence}, TEMP={st.TempExistence}]"
                : (!string.IsNullOrWhiteSpace(sel.LastVerifiedServerSummary) ? $"[最終確認: {sel.LastVerifiedServerSummary}]" : "");
            string blockStr = !string.IsNullOrWhiteSpace(sel.ManualReviewBlockingReason) ? sel.ManualReviewBlockingReason : sel.Note;
            var retainedRecs = engine.GetRetainedPreservationRecordsForActiveConnection();
            int retainedPathCnt = retainedRecs.Sum(r => r.RetainedServerAuxiliaryPaths?.Count ?? 0);
            int webSensCnt = retainedRecs.Sum(r => r.RetainedServerAuxiliaryPaths?.Count(rp => FtpTransferEngine.IsWebSensitiveAuxiliaryPath(rp, r.RemotePath)) ?? 0);
            string retainedLine = retainedPathCnt > 0
                ? $"\n[サーバー保持済みの旧補助候補: {retainedPathCnt}件 / 公開Web要注意: {webSensCnt}件 — AI診断ログをコピーして詳細確認・手動整理してください]"
                : "";
            lblHint.Text = $"{sel.State}{priorStr} | {sel.ManualReviewReasonCode}: {reasonDesc} {liveStr}\n{blockStr}{retainedLine}";
            NotifyRecoveryTextOrVisibilityChanged();
        }

        void RefreshButtons()
        {
            bool hasEntry = lvEntries.SelectedItem is UploadJournalEntry;
            bool inspected = lastStatus != null && lvEntries.SelectedItem is UploadJournalEntry sel && lastStatus.Entry.Id == sel.Id;
            var selCand = lvCandidates.SelectedItem as FtpTransferEngine.RecoveryCandidateItem;
            bool isAuxExists = selCand != null && selCand.Kind != "MAIN" && selCand.Existence == RemoteFileExistence.Exists;
            bool allGone = inspected && lastStatus!.Candidates.All(c => c.Existence == RemoteFileExistence.NotFound);

            bool roMode = engine.IsReadOnlySession;
            btnAutoRecoverAll.IsEnabled = !roMode && !busy && entries.Count > 0;
            btnInspectAll.IsEnabled = !busy && entries.Count > 0;
            btnAdvancedMenu.IsEnabled = !busy && hasEntry;
            btnCopyAiDiag.IsEnabled = !busy && (entries.Count > 0 || currentRetainedHistory.Count > 0 || currentUnverifiableHistoryCount > 0);
            btnInspect.IsEnabled = !busy && hasEntry;
            btnDownload.IsEnabled = !busy && inspected && lastStatus!.Candidates.Any(c => c.Existence == RemoteFileExistence.Exists);
            btnRestore.IsEnabled = !roMode && !busy && inspected && isAuxExists;
            btnDeleteOne.IsEnabled = !roMode && !busy && inspected && isAuxExists;
            btnKeepMain.IsEnabled = !roMode && !busy && inspected && lastStatus!.MainExistence == RemoteFileExistence.Exists;
            btnKeepAll.IsEnabled = !roMode && !busy && inspected;
            btnCloseGone.IsEnabled = !roMode && !busy && allGone;
            btnClose.IsEnabled = !busy;
        }

        Action<string?>? refreshRetainedHistoryUi = null;
        Action? syncPendingSelectedDetail = null;
        async Task ReloadEntriesCoreAsync(bool rethrowOnError)
        {
            string? prevSelectedId = (lvEntries.SelectedItem as UploadJournalEntry)?.Id;
            IReadOnlyList<UploadJournalEntry> latest;
            try
            {
                latest = await engine.GetPendingRecoveryEntriesAsync();
            }
            catch (Exception ex)
            {
                if (rethrowOnError) throw;
                await ShowMessageAsync(dlg, T("recovery.title"), T("recovery.load_err", ex.Message), theme, isError: true);
                refreshRetainedHistoryUi?.Invoke(null);
                syncPendingSelectedDetail?.Invoke();
                NotifyRecoveryTextOrVisibilityChanged();
                RefreshButtons();
                return;
            }
            batchLiveStatuses.Clear();
            entries.Clear();
            candidates.Clear();
            lastStatus = null;
            foreach (var e in latest) entries.Add(e);
            int nextIdx = RecoveryAndDetailLayoutHelper.ResolveReloadSelectedEntryIndex(
                entries.Select(x => x.Id).ToList(), prevSelectedId);
            lvEntries.SelectedIndex = nextIdx;
            if (nextIdx < 0)
            {
                lblHint.Text = T("recovery.none");
            }
            else if (lvEntries.SelectedItem is UploadJournalEntry nextSel)
            {
                UpdateHintForEntry(nextSel, null);
            }
            refreshRetainedHistoryUi?.Invoke(null);
            syncPendingSelectedDetail?.Invoke();
            NotifyRecoveryTextOrVisibilityChanged();
            RefreshButtons();
        }

        Task ReloadEntriesAsync() => ReloadEntriesCoreAsync(rethrowOnError: false);

        async Task InvalidateAndRefreshAfterRecoveryFailureAsync(
            IReadOnlyCollection<string>? affectedEntryIds,
            bool invalidateAllOnBatch)
        {
            await RecoveryAndDetailLayoutHelper.InvalidateAndRefreshAfterRecoveryFailureCoreAsync(
                liveStatusCache: batchLiveStatuses,
                affectedEntryIds: affectedEntryIds,
                invalidateAllOnBatch: invalidateAllOnBatch,
                getCurrentSelectedEntryId: () => (lvEntries.SelectedItem as UploadJournalEntry)?.Id,
                clearCurrentViewAndDisableActions: () =>
                {
                    lastStatus = null;
                    candidates.Clear();
                    if (lvEntries.SelectedItem is UploadJournalEntry curSel)
                        UpdateHintForEntry(curSel, null);
                    else
                    {
                        lblHint.Text = entries.Count == 0 ? T("recovery.none") : T("recovery.inspect_hint");
                        NotifyRecoveryTextOrVisibilityChanged();
                    }
                    syncPendingSelectedDetail?.Invoke();
                    RefreshButtons();
                },
                reloadEntriesAsync: () => ReloadEntriesCoreAsync(rethrowOnError: true),
                onReloadFailed: reloadEx =>
                {
                    if (lvEntries.SelectedItem is not UploadJournalEntry curSel || !batchLiveStatuses.ContainsKey(curSel.Id))
                    {
                        lastStatus = null;
                        candidates.Clear();
                        lblHint.Text = T("recovery.load_err", reloadEx.Message);
                        syncPendingSelectedDetail?.Invoke();
                        NotifyRecoveryTextOrVisibilityChanged();
                    }
                    RefreshButtons();
                });
        }

        List<FtpTransferEngine.ExpectedCandidateMetadata> BuildExpectedMeta()
            => lastStatus == null
                ? new List<FtpTransferEngine.ExpectedCandidateMetadata>()
                : lastStatus.Candidates.Select(c => new FtpTransferEngine.ExpectedCandidateMetadata(c.RemotePath, c.Size, c.ModifiedUtc, c.Existence)).ToList();

        lvEntries.SelectionChanged += (_, _) =>
        {
            candidates.Clear();
            lastStatus = null;
            if (lvEntries.SelectedItem is UploadJournalEntry sel)
            {
                if (batchLiveStatuses.TryGetValue(sel.Id, out var cachedSt))
                {
                    lastStatus = cachedSt;
                    foreach (var c in cachedSt.Candidates) candidates.Add(c);
                }
                UpdateHintForEntry(sel, lastStatus);
            }
            else
            {
                // v2.6.43 (P2-02): 選択解除時に旧警告・旧検証状態を残さずクリアする
                lblHint.Text = entries.Count == 0 ? T("recovery.none") : T("recovery.inspect_hint");
                NotifyRecoveryTextOrVisibilityChanged();
            }
            syncPendingSelectedDetail?.Invoke();
            RefreshButtons();
        };

        btnAutoRecoverAll.Click += async (_, _) =>
        {
            if (!engine.IsConnected) return;
            var snapIds = entries.Select(x => x.Id).ToList();
            busy = true; RefreshButtons();
            try
            {
                Func<StrictRecoveryMutationRequest, CancellationToken, Task<bool>>? strictConfirm =
                    engine.AutoRecoveryMode == AutoRecoveryMode.Strict
                        ? async (req, tok) =>
                        {
                            if (tok.IsCancellationRequested) return false;
                            return await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
                                await ShowConfirmAsync(
                                    dlg,
                                    T("recovery.strict_confirm_title"),
                                    T("recovery.strict_confirm_body", req.OperationKind, req.TargetPath, req.Summary),
                                    theme,
                                    dangerAccent: true));
                        }
                        : null;

                var summary = await engine.RunOnDemandAutoRecoveryAsync(
                    reevaluateManualReview: true,
                    log: log,
                    ct: CancellationToken.None,
                    confirmStrictServerMutationAsync: strictConfirm);
                await ReloadEntriesAsync();
                await ShowMessageAsync(
                    dlg,
                    T("recovery.title"),
                    T("recovery.batch_auto_done", summary.AutoResolvedCount, summary.PriorManualReviewResolvedCount, summary.StillPendingCount, summary.ManualReviewCount),
                    theme);
            }
            catch (Exception ex)
            {
                await InvalidateAndRefreshAfterRecoveryFailureAsync(snapIds, invalidateAllOnBatch: true);
                await ShowMessageAsync(dlg, T("recovery.title"), ex.Message, theme, isError: true);
            }
            finally { busy = false; RefreshButtons(); }
        };

        btnInspectAll.Click += async (_, _) =>
        {
            if (entries.Count == 0) return;
            var snap = entries.ToList();
            busy = true; RefreshButtons();
            try
            {
                var inspectedMap = await engine.InspectAllPendingRecoveryEntriesAsync(
                    snap,
                    (done, tot, path) => Avalonia.Threading.Dispatcher.UIThread.Post(() => lblHint.Text = $"[{done}/{tot}] サーバー状態を再検証中... {path}"),
                    CancellationToken.None);
                batchLiveStatuses.Clear();
                foreach (var kv in inspectedMap) batchLiveStatuses[kv.Key] = kv.Value;

                if (lvEntries.SelectedItem is UploadJournalEntry sel)
                {
                    if (batchLiveStatuses.TryGetValue(sel.Id, out var selSt))
                    {
                        lastStatus = selSt;
                        candidates.Clear();
                        foreach (var c in selSt.Candidates) candidates.Add(c);
                        UpdateHintForEntry(sel, selSt);
                    }
                    else
                    {
                        lastStatus = null;
                        candidates.Clear();
                        UpdateHintForEntry(sel, null);
                    }
                }
                else
                {
                    lastStatus = null;
                    candidates.Clear();
                    lblHint.Text = entries.Count == 0 ? T("recovery.none") : T("recovery.batch_inspect_done", inspectedMap.Count);
                }
                syncPendingSelectedDetail?.Invoke();
                NotifyRecoveryTextOrVisibilityChanged();
                log($"[Auto-Recovery 2.1] {T("recovery.batch_inspect_done", inspectedMap.Count)}");
            }
            catch (Exception ex)
            {
                // v2.6.45 (P2-02): 一括再検証失敗時は対象全エントリの古い検証キャッシュを無効化し、
                // 現在の選択対象が未検証になった場合は候補一覧・警告・詳細・操作ボタンを未検証状態へ同期する。
                RecoveryAndDetailLayoutHelper.InvalidateInspectionCacheOnBatchFailure(
                    batchLiveStatuses, snap.Select(x => x.Id));
                if (lvEntries.SelectedItem is UploadJournalEntry curSel)
                {
                    if (!batchLiveStatuses.ContainsKey(curSel.Id))
                    {
                        lastStatus = null;
                        candidates.Clear();
                        UpdateHintForEntry(curSel, null);
                        syncPendingSelectedDetail?.Invoke();
                    }
                }
                else
                {
                    lastStatus = null;
                    candidates.Clear();
                    lblHint.Text = entries.Count == 0 ? T("recovery.none") : T("recovery.inspect_hint");
                    syncPendingSelectedDetail?.Invoke();
                    NotifyRecoveryTextOrVisibilityChanged();
                }
                RefreshButtons();
                await ShowMessageAsync(dlg, T("recovery.title"), ex.Message, theme, isError: true);
            }
            finally { busy = false; RefreshButtons(); }
        };

        btnCopyAiDiag.Click += async (_, _) =>
        {
            try
            {
                var entrySnapshot = entries.ToList();
                var liveSnapshot = new Dictionary<string, FtpTransferEngine.RecoveryRemoteStatus>(batchLiveStatuses, StringComparer.Ordinal);
                var loadResCopy = await Task.Run(() => engine.GetRetainedPreservationLoadResultForActiveConnection());
                currentRetainedHistory = loadResCopy.Records;
                currentUnverifiableHistoryCount = loadResCopy.UnverifiableCount;
                if (entrySnapshot.Count == 0 && currentRetainedHistory.Count == 0 && currentUnverifiableHistoryCount == 0) return;
                string report = await Task.Run(() => engine.BuildAiRecoveryDiagnosticReport(entrySnapshot, liveSnapshot));
                var top = TopLevel.GetTopLevel(dlg);
                if (top?.Clipboard != null)
                {
                    await top.Clipboard.SetTextAsync(report);
                    string msg = currentRetainedHistory.Count > 0
                        ? T("recovery.ai_diag_copied_with_retained", entrySnapshot.Count, currentRetainedHistory.Count)
                        : T("recovery.ai_diag_copied", entrySnapshot.Count);
                    await ShowMessageAsync(dlg, T("recovery.title"), msg, theme);
                }
            }
            catch (Exception ex)
            {
                await ShowMessageAsync(dlg, T("recovery.title"), ex.Message, theme, isError: true);
            }
        };
        lvCandidates.SelectionChanged += (_, _) => RefreshButtons();

        btnInspect.Click += async (_, _) =>
        {
            if (lvEntries.SelectedItem is not UploadJournalEntry entry) return;
            string inspectedId = entry.Id;
            busy = true; RefreshButtons();
            try
            {
                var inspectedStatus = await engine.InspectRecoveryEntryAsync(entry, CancellationToken.None);
                batchLiveStatuses[inspectedId] = inspectedStatus;
                // v2.6.43 (P2-02): 非同期再検証中に別エントリへ選択変更された場合は
                // キャッシュのみ更新し、現在の選択対象の表示を上書きしない。
                string? currentSelId = (lvEntries.SelectedItem as UploadJournalEntry)?.Id;
                if (RecoveryAndDetailLayoutHelper.ShouldApplyAsyncInspectionResultToView(inspectedId, currentSelId))
                {
                    lastStatus = inspectedStatus;
                    candidates.Clear();
                    foreach (var c in inspectedStatus.Candidates) candidates.Add(c);
                    UpdateHintForEntry(entry, inspectedStatus);
                    syncPendingSelectedDetail?.Invoke();
                }
            }
            catch (Exception ex)
            {
                // v2.6.45 (P2-02): 個別再検証失敗時は対象エントリ ID の古い検証キャッシュを無効化する。
                // 別エントリへ選択変更されている場合はその画面を上書きせず、同一エントリ選択中のみ画面を未検証へ同期する。
                RecoveryAndDetailLayoutHelper.InvalidateInspectionCacheOnSingleFailure(batchLiveStatuses, inspectedId);
                string? currentSelId = (lvEntries.SelectedItem as UploadJournalEntry)?.Id;
                if (RecoveryAndDetailLayoutHelper.ShouldApplyAsyncInspectionResultToView(inspectedId, currentSelId))
                {
                    lastStatus = null;
                    candidates.Clear();
                    if (lvEntries.SelectedItem is UploadJournalEntry curSel)
                        UpdateHintForEntry(curSel, null);
                    syncPendingSelectedDetail?.Invoke();
                }
                RefreshButtons();
                await ShowMessageAsync(dlg, T("recovery.title"), ex.Message, theme, isError: true);
            }
            finally { busy = false; RefreshButtons(); }
        };

        btnDownload.Click += async (_, _) =>
        {
            if (lastStatus == null) return;
            var top = TopLevel.GetTopLevel(dlg);
            if (top?.StorageProvider == null) return;
            var picked = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = T("recovery.download_dir_desc"), AllowMultiple = false });
            string? folder = picked.FirstOrDefault()?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(folder)) return;

            busy = true; RefreshButtons();
            try
            {
                var existing = lastStatus.Candidates.Where(c => c.Existence == RemoteFileExistence.Exists).ToList();
                var (outDir, saved) = await engine.DownloadRecoveryCandidatesToLocalAsync(lastStatus.Entry, existing, folder, CancellationToken.None);
                await ShowMessageAsync(dlg, T("recovery.title"), T("recovery.download_done", saved, outDir), theme);
            }
            catch (Exception ex)
            {
                await ShowMessageAsync(dlg, T("recovery.title"), ex.Message, theme, isError: true);
            }
            finally { busy = false; RefreshButtons(); }
        };

        btnRestore.Click += async (_, _) =>
        {
            if (lastStatus == null || lvCandidates.SelectedItem is not FtpTransferEngine.RecoveryCandidateItem cand || cand.Kind == "MAIN") return;
            var targetStatus = lastStatus;
            string targetEntryId = targetStatus.Entry.Id;
            if (!await ShowConfirmAsync(dlg, T("recovery.title"), T("recovery.confirm_restore_selected", cand.Kind, cand.RemotePath, targetStatus.Entry.RemotePath), theme)) return;
            var expectedMeta = BuildExpectedMeta();
            busy = true; RefreshButtons();
            try
            {
                await engine.ResolveRecoveryRestoreCandidateAsync(
                    entryId: targetEntryId,
                    candidateRemotePath: cand.RemotePath,
                    candidateKind: cand.Kind,
                    log: log,
                    ct: CancellationToken.None,
                    expectedUpdatedAtUtc: targetStatus.Entry.UpdatedAtUtc,
                    expectedMetadata: expectedMeta);
                await ReloadEntriesAsync();
            }
            catch (Exception ex)
            {
                await InvalidateAndRefreshAfterRecoveryFailureAsync(new[] { targetEntryId }, invalidateAllOnBatch: false);
                await ShowMessageAsync(dlg, T("recovery.title"), ex.Message, theme, isError: true);
            }
            finally { busy = false; RefreshButtons(); }
        };

        btnDeleteOne.Click += async (_, _) =>
        {
            if (lastStatus == null || lvCandidates.SelectedItem is not FtpTransferEngine.RecoveryCandidateItem cand || cand.Kind == "MAIN") return;
            var targetStatus = lastStatus;
            string targetEntryId = targetStatus.Entry.Id;
            if (!await ShowConfirmAsync(dlg, T("recovery.title"), T("recovery.confirm_delete_selected", cand.Kind, cand.RemotePath), theme, dangerAccent: true)) return;
            var expectedMeta = BuildExpectedMeta();
            busy = true; RefreshButtons();
            try
            {
                await engine.ResolveRecoveryDeleteSingleCandidateAsync(
                    entryId: targetEntryId,
                    candidateRemotePath: cand.RemotePath,
                    log: log,
                    ct: CancellationToken.None,
                    expectedUpdatedAtUtc: targetStatus.Entry.UpdatedAtUtc,
                    expectedMetadata: expectedMeta);
                await ReloadEntriesAsync();
            }
            catch (Exception ex)
            {
                await InvalidateAndRefreshAfterRecoveryFailureAsync(new[] { targetEntryId }, invalidateAllOnBatch: false);
                await ShowMessageAsync(dlg, T("recovery.title"), ex.Message, theme, isError: true);
            }
            finally { busy = false; RefreshButtons(); }
        };

        btnKeepMain.Click += async (_, _) =>
        {
            if (lastStatus == null) return;
            var targetStatus = lastStatus;
            string targetEntryId = targetStatus.Entry.Id;
            var auxPaths = targetStatus.Candidates.Where(c => c.Kind != "MAIN" && c.Existence == RemoteFileExistence.Exists).Select(c => c.RemotePath).ToList();
            string listStr = auxPaths.Count > 0 ? string.Join("\n", auxPaths) : "(none)";
            if (!await ShowConfirmAsync(dlg, T("recovery.title"), T("recovery.confirm_keep_main_list", targetStatus.Entry.RemotePath, listStr), theme, dangerAccent: true)) return;
            var expectedMeta = BuildExpectedMeta();
            busy = true; RefreshButtons();
            try
            {
                await engine.ResolveRecoveryKeepMainAsync(
                    entryId: targetEntryId,
                    approvedDeletePaths: auxPaths,
                    log: log,
                    ct: CancellationToken.None,
                    expectedUpdatedAtUtc: targetStatus.Entry.UpdatedAtUtc,
                    expectedMetadata: expectedMeta);
                await ReloadEntriesAsync();
            }
            catch (Exception ex)
            {
                await InvalidateAndRefreshAfterRecoveryFailureAsync(new[] { targetEntryId }, invalidateAllOnBatch: false);
                await ShowMessageAsync(dlg, T("recovery.title"), ex.Message, theme, isError: true);
            }
            finally { busy = false; RefreshButtons(); }
        };

        btnKeepAll.Click += async (_, _) =>
        {
            if (lastStatus == null) return;
            var targetStatus = lastStatus;
            string targetEntryId = targetStatus.Entry.Id;
            if (!await ShowConfirmAsync(dlg, T("recovery.title"), T("recovery.confirm_keep_all_unlock", targetStatus.Entry.RemotePath), theme)) return;
            var expectedMeta = BuildExpectedMeta();
            busy = true; RefreshButtons();
            try
            {
                await engine.ResolveRecoveryKeepAllUnlockAsync(
                    entryId: targetEntryId,
                    log: log,
                    ct: CancellationToken.None,
                    expectedUpdatedAtUtc: targetStatus.Entry.UpdatedAtUtc,
                    expectedMetadata: expectedMeta);
                await ReloadEntriesAsync();
            }
            catch (Exception ex)
            {
                await InvalidateAndRefreshAfterRecoveryFailureAsync(new[] { targetEntryId }, invalidateAllOnBatch: false);
                await ShowMessageAsync(dlg, T("recovery.title"), ex.Message, theme, isError: true);
            }
            finally { busy = false; RefreshButtons(); }
        };

        btnCloseGone.Click += async (_, _) =>
        {
            if (lastStatus == null) return;
            var targetStatus = lastStatus;
            string targetEntryId = targetStatus.Entry.Id;
            if (!await ShowConfirmAsync(dlg, T("recovery.title"), T("recovery.confirm_close_all_gone", targetStatus.Entry.RemotePath), theme)) return;
            var expectedMeta = BuildExpectedMeta();
            busy = true; RefreshButtons();
            try
            {
                await engine.ResolveRecoveryCloseWhenAllGoneAsync(
                    entryId: targetEntryId,
                    log: log,
                    ct: CancellationToken.None,
                    expectedUpdatedAtUtc: targetStatus.Entry.UpdatedAtUtc,
                    expectedMetadata: expectedMeta);
                await ReloadEntriesAsync();
            }
            catch (Exception ex)
            {
                await InvalidateAndRefreshAfterRecoveryFailureAsync(new[] { targetEntryId }, invalidateAllOnBatch: false);
                await ShowMessageAsync(dlg, T("recovery.title"), ex.Message, theme, isError: true);
            }
            finally { busy = false; RefreshButtons(); }
        };

        btnClose.Click += (_, _) => dlg.Close(true);

        DockPanel.SetDock(actionWrap, Dock.Bottom);
        root.Children.Add(actionWrap);

        // v2.6.38 (P2-02 / P2-03): 固定高 Height=170 を廃止し、比例 Star 行＋ドラッグ可能 GridSplitter＋
        // 上限高さ付きスクロール警告＋横スクロール＋選択行全文表示欄により、1280x720@200% の狭縦幅でも
        // 保留一覧・復旧候補一覧・全文パスのすべてを確実に閲覧可能にする。
        ScrollViewer.SetHorizontalScrollBarVisibility(lvEntries, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollBarVisibility(lvCandidates, ScrollBarVisibility.Auto);
        var hintScroll = WrapHeaderInBoundedScroll(
            MakeSelectableWrappedText("", theme.AccentWarning),
            maxHeight: 84,
            margin: new Thickness(0, 4, 0, 4));
        // Keep lblHint synced into selectable hintScroll container (or place lblHint directly inside bounded ScrollViewer!)
        hintScroll.Content = lblHint;
        var centerSplitter = new GridSplitter
        {
            Height = 4,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = theme.BorderBrush,
            ResizeDirection = GridResizeDirection.Rows
        };
        var lblSelectedPendingFull = MakeSelectableWrappedText("", theme.TextSecondary, fontSize: 11);
        var selectedPendingDetail = new Border
        {
            Background = theme.BgSubPanel,
            BorderBrush = theme.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(6, 4),
            Margin = new Thickness(0, 4, 0, 0),
            IsVisible = false,
            Child = WrapHeaderInBoundedScroll(lblSelectedPendingFull, maxHeight: 48)
        };
        // v2.6.41 / v2.6.43 (P2-02): 極小画面・高DPI (1280x720@200%/250%等) で 3 領域の実用最小高さを確保できない場合のみ
        // 同一コントロールを無損失でコンパクトサブタブへ切り替える。
        var compactPendingTabs = new TabControl();
        var compactEntriesTab = new TabItem { Header = T("recovery.col_path") };
        var compactCandidatesTab = new TabItem { Header = T("recovery.cand_header").TrimEnd(':', '：') };
        var compactDetailStack = new StackPanel { Spacing = 6, Margin = new Thickness(2) };
        var compactDetailTab = new TabItem { Header = T("recovery.col_note"), Content = WrapInBodyScroll(compactDetailStack) };
        compactPendingTabs.Items.Add(compactEntriesTab);
        compactPendingTabs.Items.Add(compactCandidatesTab);
        compactPendingTabs.Items.Add(compactDetailTab);

        bool isCompactPendingLayout = false;
        // v2.6.41 / v2.6.43 (P2-02): 保留一覧・候補一覧・コンパクトサブタブの共有詳細欄を一元管理し、
        // 選択解除・一覧クリア・復旧完了・サブタブ切替時に古い詳細を確実に消去・同期する。
        bool preferCandidateDetail = false;
        syncPendingSelectedDetail = () =>
        {
            string? entryText = lvEntries.SelectedItem is UploadJournalEntry selE
                ? $"{selE.RemotePath} [{selE.State}] {selE.ManualReviewBlockingReason}".Trim()
                : null;
            string? candText = lvCandidates.SelectedItem is FtpTransferEngine.RecoveryCandidateItem selC
                ? $"[{selC.Kind}] {selC.RemotePath} ({selC.Existence}, {(selC.Size >= 0 ? ThemePalette.FormatBytes(selC.Size) : "-")})"
                : null;
            var (visible, text) = isCompactPendingLayout
                ? RecoveryAndDetailLayoutHelper.ResolveCompactPendingRecoveryDetail(
                    compactPendingTabs.SelectedIndex, preferCandidateDetail, entryText, candText)
                : RecoveryAndDetailLayoutHelper.ResolvePendingRecoveryDetail(
                    preferCandidateDetail, entryText, candText);
            bool visChanged = selectedPendingDetail.IsVisible != visible;
            lblSelectedPendingFull.Text = text;
            selectedPendingDetail.IsVisible = visible;
            if (visChanged)
            {
                NotifyRecoveryTextOrVisibilityChanged();
            }
        };
        lvEntries.SelectionChanged += (_, _) =>
        {
            preferCandidateDetail = false;
            syncPendingSelectedDetail();
        };
        lvCandidates.SelectionChanged += (_, _) =>
        {
            preferCandidateDetail = lvCandidates.SelectedItem != null;
            syncPendingSelectedDetail();
        };
        compactPendingTabs.SelectionChanged += (_, _) => syncPendingSelectedDetail();
        syncPendingSelectedDetail();

        var centerGrid = new Grid { RowDefinitions = RowDefinitions.Parse("*,Auto,4,*,Auto") };
        Grid.SetRow(lvEntries, 0);
        Grid.SetRow(hintScroll, 1);
        Grid.SetRow(centerSplitter, 2);
        Grid.SetRow(lvCandidates, 3);
        Grid.SetRow(selectedPendingDetail, 4);
        centerGrid.Children.Add(lvEntries);
        centerGrid.Children.Add(hintScroll);
        centerGrid.Children.Add(centerSplitter);
        centerGrid.Children.Add(lvCandidates);
        centerGrid.Children.Add(selectedPendingDetail);

        var lblRetainedDesc = new TextBlock
        {
            Text = T("recovery.retained_desc"),
            TextWrapping = TextWrapping.Wrap,
            Foreground = theme.TextSecondary,
            Margin = new Thickness(0, 4, 0, 6)
        };
        var lvRetained = new ListBox
        {
            ItemsSource = retainedRows,
            Background = theme.BgList,
            BorderBrush = theme.BorderBrush,
            BorderThickness = new Thickness(1),
            ItemTemplate = new FuncDataTemplate<(string AuxPath, string TargetPath, bool IsWebSensitive, string VerifyLabel, string CompletedAtUtc, string ManifestPath)>((item, _) =>
            {
                var g = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("200,145,115,180,115,*") };
                var c0 = new TextBlock { Text = item.AuxPath, TextTrimming = TextTrimming.CharacterEllipsis };
                var c1 = new TextBlock { Text = item.TargetPath, Margin = new Thickness(6, 0), TextTrimming = TextTrimming.CharacterEllipsis };
                var c2 = new TextBlock { Text = item.IsWebSensitive ? T("recovery.retained_web_warn") : T("recovery.retained_web_normal"), Margin = new Thickness(6, 0), Foreground = item.IsWebSensitive ? theme.AccentDanger : theme.TextSecondary };
                var c3 = new TextBlock { Text = item.VerifyLabel, Margin = new Thickness(6, 0), TextTrimming = TextTrimming.CharacterEllipsis, Foreground = theme.TextPrimary };
                var c4 = new TextBlock { Text = item.CompletedAtUtc, Margin = new Thickness(6, 0), Foreground = theme.TextSecondary };
                var c5 = new TextBlock { Text = item.ManifestPath, Margin = new Thickness(6, 0), TextTrimming = TextTrimming.CharacterEllipsis, Foreground = theme.TextSecondary };
                Grid.SetColumn(c0, 0); Grid.SetColumn(c1, 1); Grid.SetColumn(c2, 2); Grid.SetColumn(c3, 3); Grid.SetColumn(c4, 4); Grid.SetColumn(c5, 5);
                g.Children.Add(c0); g.Children.Add(c1); g.Children.Add(c2); g.Children.Add(c3); g.Children.Add(c4); g.Children.Add(c5);
                return g;
            })
        };
        var btnOpenPreservedDir = MakeButton(T("recovery.btn_open_preserved_dir"), theme);
        var btnVerifyFullAsync = MakeButton(T("recovery.btn_verify_preserved_full"), theme);
        var lblVerifyStatus = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Foreground = theme.TextSecondary, Margin = new Thickness(6, 4, 0, 0) };
        CancellationTokenSource? fullVerifyCts = null;
        dlg.Closed += (_, _) => { try { fullVerifyCts?.Cancel(); fullVerifyCts?.Dispose(); } catch { } fullVerifyCts = null; };

        btnOpenPreservedDir.Click += (_, _) =>
        {
            string? targetDir = null;
            if (lvRetained.SelectedItem is ValueTuple<string, string, bool, string, string, string> selRow && !string.IsNullOrWhiteSpace(selRow.Item6))
            {
                targetDir = Path.GetDirectoryName(selRow.Item6);
            }
            if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir))
            {
                targetDir = FtpTransferEngine.GetRecoveryPreservationRootDirectory();
            }
            if (!string.IsNullOrWhiteSpace(targetDir) && Directory.Exists(targetDir))
            {
                try
                {
                    if (OperatingSystem.IsMacOS())
                    {
                        var psi = new System.Diagnostics.ProcessStartInfo("open") { UseShellExecute = false };
                        psi.ArgumentList.Add(targetDir);
                        System.Diagnostics.Process.Start(psi);
                    }
                    else if (OperatingSystem.IsLinux())
                    {
                        var psi = new System.Diagnostics.ProcessStartInfo("xdg-open") { UseShellExecute = false };
                        psi.ArgumentList.Add(targetDir);
                        System.Diagnostics.Process.Start(psi);
                    }
                    else
                    {
                        var psi = new System.Diagnostics.ProcessStartInfo("explorer.exe") { UseShellExecute = false }; psi.ArgumentList.Add(targetDir); System.Diagnostics.Process.Start(psi);
                    }
                }
                catch { }
            }
        };
        btnVerifyFullAsync.Click += async (_, _) =>
        {
            if (fullVerifyCts != null)
            {
                try { fullVerifyCts.Cancel(); } catch { }
                return;
            }
            if (currentRetainedHistory.Count == 0) return;
            var cts = new CancellationTokenSource();
            fullVerifyCts = cts;
            string runToken = Guid.NewGuid().ToString("N");
            SetButtonText(btnVerifyFullAsync, T("recovery.btn_verify_preserved_cancel"));
            lblVerifyStatus.Text = T("recovery.verify_progress", 0, currentRetainedHistory.Count);
            try
            {
                var prog = new Progress<(int Completed, int Total, string RemotePath)>(p =>
                    lblVerifyStatus.Text = T("recovery.verify_progress", p.Completed, p.Total));
                var snapshot = currentRetainedHistory.ToList();
                var freshResults = await FtpTransferEngine.VerifyRetainedPreservationRecordsFullAsync(snapshot, prog, cts.Token, verifyRunToken: runToken);
                // v2.3.29 (P2-01): 実行トークンは検証完了直後の 1 回表示のみに使用し、画面へ常駐保持しない。
                refreshRetainedHistoryUi?.Invoke(runToken);
                var sum = FtpTransferEngine.SummarizePreservationVerificationResults(freshResults.Values);
                lblVerifyStatus.Text = T("recovery.verify_done_summary", sum.VerifiedCount, sum.PastCachedCount, sum.UnverifiedCount, sum.IssueCount);
            }
            catch (OperationCanceledException)
            {
                refreshRetainedHistoryUi?.Invoke(null);
                lblVerifyStatus.Text = T("recovery.verify_canceled");
            }
            catch (Exception ex)
            {
                refreshRetainedHistoryUi?.Invoke(null);
                lblVerifyStatus.Text = ex.Message;
            }
            finally
            {
                if (ReferenceEquals(fullVerifyCts, cts)) fullVerifyCts = null;
                cts.Dispose();
                SetButtonText(btnVerifyFullAsync, T("recovery.btn_verify_preserved_full"));
            }
        };

        var retainedBottom = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        retainedBottom.Children.Add(btnOpenPreservedDir);
        retainedBottom.Children.Add(btnVerifyFullAsync);
        retainedBottom.Children.Add(lblVerifyStatus);

        ScrollViewer.SetHorizontalScrollBarVisibility(lvRetained, ScrollBarVisibility.Auto);
        var lblRetainedSelectedDetail = MakeSelectableWrappedText("", theme.TextSecondary, fontSize: 11);
        var retainedSelectedBorder = new Border
        {
            Background = theme.BgSubPanel,
            BorderBrush = theme.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(6, 4),
            Margin = new Thickness(0, 4, 0, 0),
            IsVisible = false,
            Child = WrapHeaderInBoundedScroll(lblRetainedSelectedDetail, maxHeight: 54)
        };
        // v2.6.41 (P2-03): 保全履歴の選択解除・再検証更新・一覧クリア時に詳細欄を同期・消去する。
        void SyncRetainedSelectedDetail()
        {
            string? detail = lvRetained.SelectedItem is ValueTuple<string, string, bool, string, string, string> row
                ? $"{row.Item1} -> {row.Item2} | {row.Item4} | {row.Item6}"
                : null;
            var (visible, text) = RecoveryAndDetailLayoutHelper.ResolveDetailStripState(detail);
            lblRetainedSelectedDetail.Text = text;
            retainedSelectedBorder.IsVisible = visible;
        }
        lvRetained.SelectionChanged += (_, _) => SyncRetainedSelectedDetail();
        SyncRetainedSelectedDetail();

        var retainedDescScroll = WrapHeaderInBoundedScroll(lblRetainedDesc, maxHeight: 64, margin: new Thickness(0, 2, 0, 4));
        var retainedPanel = new DockPanel();
        DockPanel.SetDock(retainedDescScroll, Dock.Top);
        DockPanel.SetDock(retainedBottom, Dock.Bottom);
        DockPanel.SetDock(retainedSelectedBorder, Dock.Bottom);
        retainedPanel.Children.Add(retainedDescScroll);
        retainedPanel.Children.Add(retainedBottom);
        retainedPanel.Children.Add(retainedSelectedBorder);
        retainedPanel.Children.Add(lvRetained);

        var tabPending = new TabItem { Header = T("recovery.tab_pending", entries.Count), Content = centerGrid };
        var tabRetained = new TabItem { Header = T("recovery.tab_retained", 0), Content = retainedPanel };
        var tabs = new TabControl();
        tabs.Items.Add(tabPending);
        tabs.Items.Add(tabRetained);
        tabs.SelectionChanged += (_, _) =>
        {
            syncPendingSelectedDetail?.Invoke();
            SyncRetainedSelectedDetail();
        };
        root.Children.Add(tabs);

        bool isSyncingRecoveryLayout = false;
        bool postLayoutSyncQueued = false;
        bool dialogClosed = false;
        dlg.Closed += (_, _) => dialogClosed = true;

        void SyncRecoveryResponsiveLayout(bool measuredLayoutIsCurrent)
        {
            if (isSyncingRecoveryLayout || dialogClosed) return;
            isSyncingRecoveryLayout = true;
            try
            {
                double winH = dlg.Bounds.Height > 40 ? dlg.Bounds.Height : (double.IsNaN(dlg.Height) ? 620.0 : dlg.Height);
                double winW = dlg.Bounds.Width > 80 ? dlg.Bounds.Width : (double.IsNaN(dlg.Width) ? 920.0 : dlg.Width);
                double descH = descScroll.Bounds.Height > 10 ? descScroll.Bounds.Height : 52.0;
                double footerH = actionWrap.Bounds.Height > 10 ? actionWrap.Bounds.Height : 48.0;
                double tabBodyH = tabs.Bounds.Height > 40 ? Math.Max(0, tabs.Bounds.Height - 36.0) : 0.0;
                double warnH = measuredLayoutIsCurrent ? hintScroll.Bounds.Height : 0.0;
                double detailH = (measuredLayoutIsCurrent && selectedPendingDetail.IsVisible) ? selectedPendingDetail.Bounds.Height : 0.0;

                var plan = RecoveryAndDetailLayoutHelper.ComputeAvaloniaRecoveryPaneLayout(
                    windowHeight: winH,
                    tabContentHeight: tabBodyH,
                    descHeight: descH,
                    footerHeight: footerH,
                    measuredWarningHeight: warnH,
                    measuredDetailHeight: detailH,
                    isDetailVisible: selectedPendingDetail.IsVisible,
                    warningText: lblHint.Text,
                    availableContentWidth: Math.Max(160.0, winW - 44.0),
                    currentlyCompact: isCompactPendingLayout,
                    scale: 1.0,
                    measuredLayoutIsCurrent: measuredLayoutIsCurrent);

                descScroll.MaxHeight = plan.UseCompactTabbedMode ? 44 : 68;
                if (plan.UseCompactTabbedMode == isCompactPendingLayout) return;
                isCompactPendingLayout = plan.UseCompactTabbedMode;

                var preservedEntry = lvEntries.SelectedItem;
                var preservedCand = lvCandidates.SelectedItem;
                if (isCompactPendingLayout)
                {
                    centerGrid.Children.Clear();
                    lvEntries.MinHeight = 40;
                    lvCandidates.MinHeight = 40;
                    hintScroll.MaxHeight = double.PositiveInfinity;
                    compactEntriesTab.Content = lvEntries;
                    compactCandidatesTab.Content = lvCandidates;
                    compactDetailStack.Children.Clear();
                    compactDetailStack.Children.Add(hintScroll);
                    compactDetailStack.Children.Add(selectedPendingDetail);
                    tabPending.Content = compactPendingTabs;
                }
                else
                {
                    compactEntriesTab.Content = null;
                    compactCandidatesTab.Content = null;
                    compactDetailStack.Children.Clear();
                    lvEntries.MinHeight = 72;
                    lvCandidates.MinHeight = 72;
                    hintScroll.MaxHeight = 84;
                    Grid.SetRow(lvEntries, 0);
                    Grid.SetRow(hintScroll, 1);
                    Grid.SetRow(centerSplitter, 2);
                    Grid.SetRow(lvCandidates, 3);
                    Grid.SetRow(selectedPendingDetail, 4);
                    centerGrid.Children.Add(lvEntries);
                    centerGrid.Children.Add(hintScroll);
                    centerGrid.Children.Add(centerSplitter);
                    centerGrid.Children.Add(lvCandidates);
                    centerGrid.Children.Add(selectedPendingDetail);
                    tabPending.Content = centerGrid;
                }
                if (preservedEntry != null && entries.Contains((UploadJournalEntry)preservedEntry))
                    lvEntries.SelectedItem = preservedEntry;
                if (preservedCand != null && candidates.Contains((FtpTransferEngine.RecoveryCandidateItem)preservedCand))
                    lvCandidates.SelectedItem = preservedCand;
                syncPendingSelectedDetail?.Invoke();
            }
            finally
            {
                isSyncingRecoveryLayout = false;
            }
        }

        // v2.6.45 (P2-01): 警告文・詳細欄の変更直後の古い Bounds.Height 誤参照を防ぐため、
        // レイアウト計測完了後に最新 Bounds.Height で 1 回だけ再評価する遅延ポストと SizeChanged 監視を併用する。
        void SchedulePostLayoutRecoverySync()
        {
            if (postLayoutSyncQueued || dialogClosed) return;
            postLayoutSyncQueued = true;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                postLayoutSyncQueued = false;
                if (!dialogClosed) SyncRecoveryResponsiveLayout(measuredLayoutIsCurrent: true);
            }, Avalonia.Threading.DispatcherPriority.Background);
        }

        syncRecoveryResponsiveLayout = SyncRecoveryResponsiveLayout;
        schedulePostLayoutRecoverySync = SchedulePostLayoutRecoverySync;
        dlg.Opened += (_, _) => SchedulePostLayoutRecoverySync();
        dlg.SizeChanged += (_, _) => SyncRecoveryResponsiveLayout(measuredLayoutIsCurrent: true);
        dlg.ScalingChanged += (_, _) => SchedulePostLayoutRecoverySync();
        hintScroll.SizeChanged += (_, _) => SchedulePostLayoutRecoverySync();
        lblHint.SizeChanged += (_, _) => SchedulePostLayoutRecoverySync();
        selectedPendingDetail.SizeChanged += (_, _) => SchedulePostLayoutRecoverySync();
        descScroll.SizeChanged += (_, _) => SchedulePostLayoutRecoverySync();
        actionWrap.SizeChanged += (_, _) => SchedulePostLayoutRecoverySync();
        tabs.SizeChanged += (_, _) => SchedulePostLayoutRecoverySync();

        refreshRetainedHistoryUi = (oneShotFreshRunToken) =>
        {
            (string AuxPath, string TargetPath, string ManifestPath)? prevSelectedKey =
                lvRetained.SelectedItem is ValueTuple<string, string, bool, string, string, string> prevRow
                    ? (prevRow.Item1, prevRow.Item2, prevRow.Item6)
                    : null;
            RetainedPreservationLoadResult loadRes;
            try
            {
                loadRes = engine.GetRetainedPreservationLoadResultForActiveConnection();
            }
            catch
            {
                loadRes = new RetainedPreservationLoadResult(new List<PreservationCompletionRecord>(), new List<UnverifiablePreservationHistoryItem>());
            }
            currentRetainedHistory = loadRes.Records;
            currentUnverifiableHistoryCount = loadRes.UnverifiableCount;
            retainedRows.Clear();
            var evalList = new List<PreservationVerificationResult>();
            foreach (var hr in currentRetainedHistory)
            {
                if (hr.RetainedServerAuxiliaryPaths == null) continue;
                PreservationVerificationResult vr = FtpTransferEngine.EvaluatePreservationRecordMetadataFast(hr, oneShotFreshRunToken);
                evalList.Add(vr);
                string verifyLabel = FtpTransferEngine.FormatPreservationVerificationResult(vr, T);
                foreach (string rp in hr.RetainedServerAuxiliaryPaths)
                {
                    string displayAuxPath = FtpTransferEngine.FormatRetainedPathForDisplay(engine.ActiveConnectionInfo, rp, hr.RemotePath, hr.ManifestPath, hr.ManifestContentSha256);
                    string displayTargetPath = FtpTransferEngine.FormatRetainedPathForDisplay(engine.ActiveConnectionInfo, hr.RemotePath, isKnownCanonicalTargetPath: true);
                    retainedRows.Add((displayAuxPath, displayTargetPath, FtpTransferEngine.IsWebSensitiveAuxiliaryPath(rp, hr.RemotePath), verifyLabel, hr.CompletedAtUtc, hr.ManifestPath));
                }
            }
            var curSum = FtpTransferEngine.SummarizePreservationVerificationResults(evalList);
            if (fullVerifyCts == null && (currentRetainedHistory.Count > 0 || loadRes.UnverifiableCount > 0))
            {
                string statusText = T("recovery.verify_counts_header", curSum.VerifiedCount, curSum.PastCachedCount, curSum.UnverifiedCount, curSum.IssueCount);
                if (loadRes.UnverifiableCount > 0)
                {
                    statusText += T("recovery.retained_unverifiable_suffix",
                        loadRes.UnverifiableCount, loadRes.AccessDeniedCount, loadRes.TransientIoErrorCount,
                        loadRes.ManifestCorruptOrConflictCount, loadRes.MissingScopeCount);
                }
                lblVerifyStatus.Text = statusText;
            }
            tabPending.Header = T("recovery.tab_pending", entries.Count);
            tabRetained.Header = T("recovery.tab_retained", retainedRows.Count);
            if (prevSelectedKey.HasValue)
            {
                int matchIdx = -1;
                for (int ri = 0; ri < retainedRows.Count; ri++)
                {
                    if (string.Equals(retainedRows[ri].AuxPath, prevSelectedKey.Value.AuxPath, StringComparison.Ordinal) &&
                        string.Equals(retainedRows[ri].TargetPath, prevSelectedKey.Value.TargetPath, StringComparison.Ordinal) &&
                        string.Equals(retainedRows[ri].ManifestPath, prevSelectedKey.Value.ManifestPath, StringComparison.Ordinal))
                    {
                        matchIdx = ri;
                        break;
                    }
                }
                lvRetained.SelectedIndex = matchIdx;
            }
            else
            {
                lvRetained.SelectedIndex = -1;
            }
            SyncRetainedSelectedDetail();
            btnOpenPreservedDir.IsEnabled = retainedRows.Count > 0 || loadRes.UnverifiableCount > 0 || Directory.Exists(FtpTransferEngine.GetRecoveryPreservationRootDirectory());
            btnVerifyFullAsync.IsEnabled = currentRetainedHistory.Count > 0;
        };
        refreshRetainedHistoryUi(null);
        if (entries.Count == 0 && (retainedRows.Count > 0 || currentUnverifiableHistoryCount > 0))
        {
            tabs.SelectedItem = tabRetained;
        }

        RefreshButtons();
        dlg.Content = root;
        await dlg.ShowDialog<bool>(owner);
    }

    public static async Task<IniImportDialogOptions?> ShowIniImportOptionsDialogAsync(
        Window owner,
        string fileName,
        IniPreviewSummary preview,
        DesktopTheme theme)
    {
        var dlg = CreateBaseDialog(T("ini.dlg_import_title"), 540, 380, theme, resizable: true, owner: owner, minWidth: 380, minHeight: 260);
        var root = new DockPanel { Margin = new Thickness(16) };

        var btnCancel = MakeButton(T("common.cancel"), theme);
        var btnOk = MakeButton(T("ini.dlg_import_ok"), theme, theme.AccentPrimary);
        var btnPanel = CreateFooterButtonWrap(btnCancel, btnOk);
        DockPanel.SetDock(btnPanel, Dock.Bottom);
        root.Children.Add(btnPanel);

        var rbMerge = MakeWrapRadioButton("IniMode", T("ini.dlg_import_merge"), isChecked: true);
        var rbReplace = MakeWrapRadioButton("IniMode", T("ini.dlg_import_replace"));
        var chkGroup = MakeWrapCheckBox(T("ini.dlg_import_group"), isChecked: true);
        var txtMaster = new TextBox { PasswordChar = '●' };

        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(MakeSelectableWrappedText(T("ini.dlg_import_summary", fileName, preview.HostCount, preview.GroupCount, preview.EncryptedPasswordCount, preview.DetectedEncodingName), theme.TextPrimary));
        body.Children.Add(rbMerge);
        body.Children.Add(rbReplace);
        body.Children.Add(chkGroup);
        body.Children.Add(new TextBlock { Text = T("ini.dlg_import_master"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
        body.Children.Add(txtMaster);
        root.Children.Add(WrapInBodyScroll(body));

        btnCancel.Click += (_, _) => dlg.Close(null);
        btnOk.Click += (_, _) => dlg.Close(new IniImportDialogOptions(rbReplace.IsChecked == true, chkGroup.IsChecked == true, txtMaster.Text ?? ""));
        dlg.Content = root;
        return await dlg.ShowDialog<IniImportDialogOptions?>(owner);
    }

    public static async Task<IniExportDialogOptions?> ShowIniExportOptionsDialogAsync(Window owner, int exportableCount, DesktopTheme theme)
    {
        var dlg = CreateBaseDialog(T("ini.dlg_export_title"), 580, 390, theme, resizable: true, owner: owner, minWidth: 400, minHeight: 280);
        var root = new DockPanel { Margin = new Thickness(16) };

        var btnCancel = MakeButton(T("common.cancel"), theme);
        var btnOk = MakeButton(T("ini.dlg_export_ok"), theme, theme.AccentPrimary);
        var btnPanel = CreateFooterButtonWrap(btnCancel, btnOk);
        DockPanel.SetDock(btnPanel, Dock.Bottom);
        root.Children.Add(btnPanel);

        var chkPass = MakeWrapCheckBox(T("ini.dlg_export_pass"), isChecked: false);
        var txtMaster = new TextBox { PasswordChar = '●', IsEnabled = false };
        var chkWeak = MakeWrapCheckBox(T("ini.dlg_export_weak_compat"), isChecked: false, isEnabled: false, foreground: theme.AccentWarning);

        void SyncExportPassInputs()
        {
            bool inc = chkPass.IsChecked == true;
            txtMaster.IsEnabled = inc;
            // P2-01 (v1.1.20): 未入力だけでなく公開既定固定鍵 ("DefaultPassword") の手入力時も互換モード明示同意を必須化
            bool allowWeak = inc && FfftpIniMigrator.IsDefaultWeakMasterPassword(txtMaster.Text);
            chkWeak.IsEnabled = allowWeak;
            if (!allowWeak) chkWeak.IsChecked = false;
        }
        chkPass.IsCheckedChanged += (_, _) => SyncExportPassInputs();
        txtMaster.TextChanged += (_, _) => SyncExportPassInputs();

        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(new TextBlock { Text = T("ini.dlg_export_info", exportableCount), TextWrapping = TextWrapping.Wrap });
        body.Children.Add(chkPass);
        body.Children.Add(new TextBlock { Text = T("ini.dlg_export_master"), TextWrapping = TextWrapping.Wrap });
        body.Children.Add(txtMaster);
        body.Children.Add(chkWeak);
        root.Children.Add(WrapInBodyScroll(body));

        btnCancel.Click += (_, _) => dlg.Close(null);
        btnOk.Click += async (_, _) =>
        {
            bool inc = chkPass.IsChecked == true;
            // P2-03 (v1.1.19): パスワード除外時は無効化された入力欄の独自マスターを渡さない
            string master = inc ? (txtMaster.Text ?? "") : "";
            bool weak = inc && chkWeak.IsChecked == true;
            if (inc)
            {
                if (FfftpIniMigrator.IsDefaultWeakMasterPassword(master))
                {
                    if (!weak)
                    {
                        string msgKey = string.IsNullOrEmpty(master)
                            ? "ini.dlg_export_master_required"
                            : "ini.dlg_export_default_key_typed";
                        await ShowMessageAsync(dlg, T("ini.dlg_export_title"), T(msgKey), theme, isError: true);
                        return;
                    }
                }
                else
                {
                    // P2-02 (v1.1.19): FFFTP 標準画面で復元可能なマスターパスワード条件を事前検証
                    var pwErr = FfftpIniMigrator.ValidateExportMasterPassword(master);
                    if (pwErr == FfftpIniMigrator.ExportMasterPasswordValidationError.LeadingOrTrailingAsciiSpace)
                    {
                        await ShowMessageAsync(dlg, T("ini.dlg_export_title"), T("ini.dlg_export_master_edge_space"), theme, isError: true);
                        return;
                    }
                    if (pwErr == FfftpIniMigrator.ExportMasterPasswordValidationError.ExceedsMaxUtf8Bytes)
                    {
                        await ShowMessageAsync(dlg, T("ini.dlg_export_title"), T("ini.dlg_export_master_too_long", Encoding.UTF8.GetByteCount(master)), theme, isError: true);
                        return;
                    }
                }
            }
            dlg.Close(new IniExportDialogOptions(inc, master, weak));
        };
        dlg.Content = root;
        return await dlg.ShowDialog<IniExportDialogOptions?>(owner);
    }

    public static async Task<bool> ConfirmResolvedUnknownTargetsAsync(
        Window owner,
        IReadOnlyList<ResolvedUnknownLocalTargetInfo> targets,
        DesktopTheme theme)
    {
        var dlg = CreateBaseDialog(T("msg.confirm_unknown_targets_title"), 640, 400, theme, resizable: true, owner: owner);
        var root = new DockPanel { Margin = new Thickness(16) };

        int totalFiles = targets.Sum(t => t.FileCount);
        long totalBytes = targets.Sum(t => t.TotalBytes);
        int scanErrs = targets.Sum(t => t.ScanErrorCount);
        string warn = scanErrs > 0 ? T("msg.confirm_unknown_targets_scan_err_warn", scanErrs) : "";
        string headerText = T("msg.confirm_unknown_targets_body", targets.Count, totalFiles, ThemePalette.FormatBytes(totalBytes)) + warn;

        var lblHeader = new TextBlock
        {
            Text = headerText,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        };
        DockPanel.SetDock(lblHeader, Dock.Top);
        root.Children.Add(lblHeader);

        var btnCancel = MakeButton(T("common.cancel"), theme);
        var btnOk = MakeButton(T("common.ok"), theme, theme.AccentWarning);
        btnCancel.Click += (_, _) => dlg.Close(false);
        btnOk.Click += (_, _) => dlg.Close(true);
        var btnPanel = CreateFooterButtonWrap(btnCancel, btnOk);
        DockPanel.SetDock(btnPanel, Dock.Bottom);
        root.Children.Add(btnPanel);

        var lines = targets.Select(t =>
            $"[{(t.IsDirectory ? T("type.folder") : T("type.file"))}] {t.LocalPath}  ({t.FileCount:N0} files / {ThemePalette.FormatBytes(t.TotalBytes)})");
        var txtList = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            Text = string.Join(Environment.NewLine, lines),
            Background = theme.BgList,
            Foreground = theme.TextPrimary
        };
        root.Children.Add(txtList);

        dlg.Content = root;
        return await dlg.ShowDialog<bool>(owner);
    }

    public sealed record ChmodDialogOptions(
        RemotePermissions Permissions,
        bool ApplySpecialBits,
        bool Recursive,
        bool ApplyToFiles,
        bool ApplyToDirectories);

    public static Task<ChmodDialogOptions?> ShowChmodDialogAsync(
        Window owner,
        string targetSummary,
        string currentPermLabel,
        string connectionDisplay,
        RemotePermissions initialPerms,
        bool allowRecursive,
        DesktopTheme theme)
        => ShowChmodDialogAsync(
            owner,
            targetSummary,
            new ChmodDialogInputHelper.ChmodInitialDialogState(
                initialPerms,
                ChmodDialogInputHelper.FormatEditorText(initialPerms, changeSpecialBits: false),
                currentPermLabel,
                false),
            connectionDisplay,
            allowRecursive,
            targetDirectoryCount: allowRecursive ? 1 : 0,
            theme);

    public static async Task<ChmodDialogOptions?> ShowChmodDialogAsync(
        Window owner,
        string targetSummary,
        ChmodDialogInputHelper.ChmodInitialDialogState initialState,
        string connectionDisplay,
        bool allowRecursive,
        int targetDirectoryCount,
        DesktopTheme theme)
    {
        RemotePermissions initialPerms = initialState.InitialPermissions ?? default;
        string currentPermLabel = initialState.CurrentPermissionsLabel;
        var dlg = CreateBaseDialog(T("chmod.title"), 560, allowRecursive ? 520 : 440, theme, resizable: true, owner: owner, minWidth: 380, minHeight: 320);
        var root = new DockPanel { Margin = new Thickness(16) };

        var btnCancel = MakeButton(T("common.cancel"), theme);
        var btnOk = MakeButton(T("common.ok"), theme, theme.AccentPrimary);
        var btnPanel = CreateFooterButtonWrap(btnCancel, btnOk);
        DockPanel.SetDock(btnPanel, Dock.Bottom);
        root.Children.Add(btnPanel);

        var body = new StackPanel { Spacing = 9 };
        body.Children.Add(MakeSelectableWrappedText($"{targetSummary}\n{T("chmod.current", currentPermLabel)}\n[{connectionDisplay}]", theme.TextPrimary));

        var grid = new Grid
        {
            ColumnDefinitions = ColumnDefinitions.Parse("*,Auto,Auto,Auto"),
            RowDefinitions = RowDefinitions.Parse("Auto,Auto,Auto,Auto")
        };

        TextBlock MakeHdr(string text) => new() { Text = text, FontWeight = FontWeight.SemiBold, FontSize = 11, Margin = new Thickness(6, 2) };
        TextBlock MakeRowLbl(string text) => new() { Text = text, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 3, 12, 3) };
        CheckBox MakeChk(bool init) => new() { IsChecked = init, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(8, 2) };

        var hR = MakeHdr(T("chmod.read")); Grid.SetColumn(hR, 1); Grid.SetRow(hR, 0);
        var hW = MakeHdr(T("chmod.write")); Grid.SetColumn(hW, 2); Grid.SetRow(hW, 0);
        var hX = MakeHdr(T("chmod.exec")); Grid.SetColumn(hX, 3); Grid.SetRow(hX, 0);
        grid.Children.Add(hR); grid.Children.Add(hW); grid.Children.Add(hX);

        var chkOR = MakeChk(initialPerms.OwnerRead);
        var chkOW = MakeChk(initialPerms.OwnerWrite);
        var chkOX = MakeChk(initialPerms.OwnerExecute);
        var chkGR = MakeChk(initialPerms.GroupRead);
        var chkGW = MakeChk(initialPerms.GroupWrite);
        var chkGX = MakeChk(initialPerms.GroupExecute);
        var chkTR = MakeChk(initialPerms.OthersRead);
        var chkTW = MakeChk(initialPerms.OthersWrite);
        var chkTX = MakeChk(initialPerms.OthersExecute);

        void AddRow(int r, string label, CheckBox cR, CheckBox cW, CheckBox cX)
        {
            var lbl = MakeRowLbl(label);
            Grid.SetColumn(lbl, 0); Grid.SetRow(lbl, r);
            Grid.SetColumn(cR, 1); Grid.SetRow(cR, r);
            Grid.SetColumn(cW, 2); Grid.SetRow(cW, r);
            Grid.SetColumn(cX, 3); Grid.SetRow(cX, r);
            grid.Children.Add(lbl); grid.Children.Add(cR); grid.Children.Add(cW); grid.Children.Add(cX);
        }

        AddRow(1, T("chmod.owner"), chkOR, chkOW, chkOX);
        AddRow(2, T("chmod.group"), chkGR, chkGW, chkGX);
        AddRow(3, T("chmod.others"), chkTR, chkTW, chkTX);
        body.Children.Add(grid);

        // P2-05 (v1.1.29): 特殊権限 (SetUID / SetGID / Sticky) は既定で各対象の既存値を保持し、明示変更時のみ適用
        var chkChangeSpecial = MakeWrapCheckBox(T("chmod.change_special"), isChecked: false);
        var chkSuid = MakeWrapCheckBox(T("chmod.setuid"), isChecked: initialPerms.SetUid, isEnabled: false, margin: new Thickness(0, 0, 10, 4));
        var chkSgid = MakeWrapCheckBox(T("chmod.setgid"), isChecked: initialPerms.SetGid, isEnabled: false, margin: new Thickness(0, 0, 10, 4));
        var chkSticky = MakeWrapCheckBox(T("chmod.sticky"), isChecked: initialPerms.StickyBit, isEnabled: false, margin: new Thickness(0, 0, 10, 4));
        var specialRow = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(18, 0, 0, 0) };
        specialRow.Children.Add(chkSuid);
        specialRow.Children.Add(chkSgid);
        specialRow.Children.Add(chkSticky);
        body.Children.Add(chkChangeSpecial);
        body.Children.Add(specialRow);

        // P1-01 (v1.1.35): 「特殊権限も変更する」がオフの間は必ず 3 桁 (BasicOctalText) のみを表示し、
        // 既存の特殊権限は上部の「現在の属性」欄でのみ示して意図しない 4 桁一括上書きを完全に防止する。
        var txtMode = new TextBox
        {
            Text = initialState.InitialEditorText,
            MaxLength = 4,
            Width = 76,
            FontFamily = new FontFamily("Consolas, Menlo, monospace"),
            FontWeight = FontWeight.Bold
        };
        var lblSym = new TextBlock
        {
            Text = initialState.InitialPermissions.HasValue
                ? ChmodDialogInputHelper.FormatPreviewSymbolic(initialState.InitialPermissions.Value, changeSpecialBits: false)
                : "---",
            VerticalAlignment = VerticalAlignment.Center,
            FontFamily = new FontFamily("Consolas, Menlo, monospace"),
            FontWeight = FontWeight.Bold
        };
        var numRow = new WrapPanel { Orientation = Orientation.Horizontal };
        txtMode.Margin = new Thickness(6, 2, 8, 2); lblSym.Margin = new Thickness(0, 2, 0, 2);
        numRow.Children.Add(new TextBlock { Text = T("chmod.numeric_label"), VerticalAlignment = VerticalAlignment.Center });
        numRow.Children.Add(txtMode);
        numRow.Children.Add(lblSym);
        body.Children.Add(numRow);

        bool syncing = false;
        void ApplyPerms(RemotePermissions p, bool updateText, bool updateSpecialChecks)
        {
            syncing = true;
            try
            {
                chkOR.IsChecked = p.OwnerRead; chkOW.IsChecked = p.OwnerWrite; chkOX.IsChecked = p.OwnerExecute;
                chkGR.IsChecked = p.GroupRead; chkGW.IsChecked = p.GroupWrite; chkGX.IsChecked = p.GroupExecute;
                chkTR.IsChecked = p.OthersRead; chkTW.IsChecked = p.OthersWrite; chkTX.IsChecked = p.OthersExecute;
                if (updateSpecialChecks)
                {
                    chkSuid.IsChecked = p.SetUid;
                    chkSgid.IsChecked = p.SetGid;
                    chkSticky.IsChecked = p.StickyBit;
                }
                bool changeSpecial = chkChangeSpecial.IsChecked == true;
                int previewSpecial = (chkSuid.IsChecked == true ? 4 : 0) | (chkSgid.IsChecked == true ? 2 : 0) | (chkSticky.IsChecked == true ? 1 : 0);
                var previewPerms = new RemotePermissions(p.Owner, p.Group, p.Others, previewSpecial);
                if (updateText)
                {
                    txtMode.Text = ChmodDialogInputHelper.FormatEditorText(previewPerms, changeSpecial);
                }
                lblSym.Text = ChmodDialogInputHelper.FormatPreviewSymbolic(previewPerms, changeSpecial);
            }
            finally { syncing = false; }
        }

        void SyncFromCheckboxes()
        {
            if (syncing) return;
            var p = RemotePermissions.FromFlags(
                chkOR.IsChecked == true, chkOW.IsChecked == true, chkOX.IsChecked == true,
                chkGR.IsChecked == true, chkGW.IsChecked == true, chkGX.IsChecked == true,
                chkTR.IsChecked == true, chkTW.IsChecked == true, chkTX.IsChecked == true,
                chkSuid.IsChecked == true, chkSgid.IsChecked == true, chkSticky.IsChecked == true);
            ApplyPerms(p, updateText: true, updateSpecialChecks: false);
        }

        chkChangeSpecial.IsCheckedChanged += (_, _) =>
        {
            bool en = chkChangeSpecial.IsChecked == true;
            chkSuid.IsEnabled = en;
            chkSgid.IsEnabled = en;
            chkSticky.IsEnabled = en;
            if (!syncing) SyncFromCheckboxes();
        };
        foreach (var c in new[] { chkOR, chkOW, chkOX, chkGR, chkGW, chkGX, chkTR, chkTW, chkTX, chkSuid, chkSgid, chkSticky })
        {
            c.IsCheckedChanged += (_, _) => SyncFromCheckboxes();
        }
        txtMode.TextChanged += (_, _) =>
        {
            if (syncing) return;
            if (RemotePermissionHelper.TryParseOctalMode(txtMode.Text, out var parsed, out bool hasExplicitSpecial))
            {
                if (hasExplicitSpecial && chkChangeSpecial.IsChecked != true)
                {
                    syncing = true;
                    chkChangeSpecial.IsChecked = true;
                    chkSuid.IsEnabled = true;
                    chkSgid.IsEnabled = true;
                    chkSticky.IsEnabled = true;
                    syncing = false;
                }
                ApplyPerms(parsed, updateText: false, updateSpecialChecks: hasExplicitSpecial);
            }
            else
            {
                lblSym.Text = "---";
            }
        };

        var presetRow = new WrapPanel { Orientation = Orientation.Horizontal };
        presetRow.Children.Add(new TextBlock { Text = T("chmod.presets_label"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 4) });
        foreach (string preset in new[] { "755", "644", "600", "700" })
        {
            var pb = MakeButton(preset, theme, minWidth: 64);
            pb.Margin = new Thickness(0, 0, 6, 4);
            string captured = preset;
            pb.Click += (_, _) =>
            {
                if (RemotePermissionHelper.TryParseOctalMode(captured, out var p))
                    ApplyPerms(p, updateText: true, updateSpecialChecks: false);
            };
            presetRow.Children.Add(pb);
        }
        body.Children.Add(presetRow);

        var chkRecursive = MakeWrapCheckBox(T("chmod.recursive"), isChecked: false, isEnabled: allowRecursive);
        chkRecursive.IsVisible = allowRecursive;
        var radAll = MakeWrapRadioButton("ChmodScope", T("chmod.scope_all"), isChecked: true, isEnabled: false);
        radAll.Margin = new Thickness(0, 0, 10, 4);
        var radFiles = MakeWrapRadioButton("ChmodScope", T("chmod.scope_files"), isChecked: false, isEnabled: false);
        radFiles.Margin = new Thickness(0, 0, 10, 4);
        var radDirs = MakeWrapRadioButton("ChmodScope", T("chmod.scope_dirs"), isChecked: false, isEnabled: false);
        radDirs.Margin = new Thickness(0, 0, 10, 4);
        var scopeRow = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(18, 0, 0, 0), IsVisible = allowRecursive };
        scopeRow.Children.Add(radAll);
        scopeRow.Children.Add(radFiles);
        scopeRow.Children.Add(radDirs);
        chkRecursive.IsCheckedChanged += (_, _) =>
        {
            bool en = chkRecursive.IsChecked == true;
            radAll.IsEnabled = en;
            radFiles.IsEnabled = en;
            radDirs.IsEnabled = en;
        };
        body.Children.Add(chkRecursive);
        body.Children.Add(scopeRow);

        root.Children.Add(WrapInBodyScroll(body));

        btnCancel.Click += (_, _) => dlg.Close(null);
        btnOk.Click += async (_, _) =>
        {
            if (!ChmodDialogInputHelper.TryConfirmSelection(
                    txtMode.Text,
                    chkChangeSpecial.IsChecked == true,
                    chkSuid.IsChecked == true,
                    chkSgid.IsChecked == true,
                    chkSticky.IsChecked == true,
                    out var finalPerms,
                    out bool applySpecial,
                    out var confirmErr))
            {
                string errKey = confirmErr == ChmodConfirmError.SpecialBitsConflict
                    ? "chmod.special_conflict"
                    : "chmod.invalid_mode";
                await ShowMessageAsync(dlg, T("chmod.title"), T(errKey), theme, isError: true);
                return;
            }
            bool rec = allowRecursive && chkRecursive.IsChecked == true;
            bool applyFiles = !rec || radAll.IsChecked == true || radFiles.IsChecked == true;
            bool applyDirs = !rec || radAll.IsChecked == true || radDirs.IsChecked == true;
            if (ChmodDialogInputHelper.RemovesAllDirectorySearchBits(finalPerms, targetDirectoryCount > 0, rec, applyDirs))
            {
                string modeLabel = ChmodDialogInputHelper.FormatEditorText(finalPerms, applySpecial);
                bool proceed = await ShowConfirmAsync(
                    dlg,
                    T("chmod.confirm_remove_dir_exec_title"),
                    T("chmod.confirm_remove_dir_exec_body", modeLabel, targetDirectoryCount),
                    theme,
                    dangerAccent: true);
                if (!proceed) return;
            }
            dlg.Close(new ChmodDialogOptions(finalPerms, applySpecial, rec, applyFiles, applyDirs));
        };

        dlg.Content = root;
        return await dlg.ShowDialog<ChmodDialogOptions?>(owner);
    }

    public sealed record SiteProtectionDialogResult(
        ServerEnvironmentKind Environment,
        string AccentColorHex,
        ServerProtectionLevel ProtectionLevel,
        bool RequireUploadBackupOnOverwrite,
        bool EnableSyncBrowsing,
        WorkspaceBoundaryMode LocalWorkspaceMode,
        List<string> AllowedLocalWorkspaceDirs,
        WorkspaceBoundaryMode RemoteWorkspaceMode,
        string RemoteWorkspaceRoot = "",
        FilenameCaseSensitivityMode FilenameCaseSensitivity = FilenameCaseSensitivityMode.Auto,
        bool SaveBookmarkImmediately = false,
        UploadTransferMode UploadTransferMode = UploadTransferMode.StandardSafe);

    public static async Task<SiteProtectionDialogResult?> ShowSiteProtectionDialogAsync(
        Window owner,
        string bookmarkLabel,
        string primaryLocalDir,
        string primaryRemoteDir,
        SiteProtectionDialogResult current,
        DesktopTheme theme,
        bool isAmazonS3 = false)
    {
        SiteProtectionDialogResult? result = null;
        var win = CreateBaseDialog(T("site_dlg.title"), 620, 500, theme, resizable: true, owner: owner);

        var root = new DockPanel { Margin = new Thickness(14) };
        var lblHeader = WrapHeaderInBoundedScroll(
            MakeSelectableWrappedText(T("site_dlg.header", bookmarkLabel), theme.TextPrimary, FontWeight.Bold),
            maxHeight: 68,
            margin: new Thickness(0, 0, 0, 8));
        DockPanel.SetDock(lblHeader, Dock.Top);

        var lblErr = new TextBlock { Foreground = theme.AccentDanger, TextWrapping = TextWrapping.Wrap, IsVisible = false, Margin = new Thickness(0, 6, 0, 0) };
        var btnBar = new WrapPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        var btnCancel = MakeButton(T("common.cancel"), theme);
        var btnApplyOnly = MakeButton(T("site_dlg.apply_unsaved_btn"), theme);
        var btnApplySave = MakeButton(T("site_dlg.apply_and_save_btn"), theme, theme.AccentPrimary);
        btnCancel.Click += (_, _) => win.Close();

        var tabs = new TabControl();

        var pnlEnv = new StackPanel { Spacing = 8, Margin = new Thickness(8) };
        var cmbEnv = new ComboBox { ItemsSource = new[] { T("env.unset"), T("env.production"), T("env.staging"), T("env.development"), T("env.other") }, SelectedIndex = Math.Clamp((int)current.Environment, 0, 4), HorizontalAlignment = HorizontalAlignment.Stretch };
        pnlEnv.Children.Add(new TextBlock { Text = T("site_dlg.env_label") }); pnlEnv.Children.Add(cmbEnv);

        var txtColor = new TextBox { Text = current.AccentColorHex ?? "", Width = 140 };
        var swatch = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1), BorderBrush = theme.BorderBrush };
        void RefreshSwatch()
        {
            string eff = ServerProtectionHelper.ResolveEffectiveAccentColorHex((ServerEnvironmentKind)Math.Clamp(cmbEnv.SelectedIndex, 0, 4), txtColor.Text);
            swatch.Background = ServerProtectionHelper.IsValidHexColor(eff) ? new SolidColorBrush(Color.Parse(eff)) : theme.BgSubPanel;
        }
        var btnResetColor = MakeButton(T("site_dlg.color_reset"), theme);
        btnResetColor.Click += (_, _) => { txtColor.Text = ServerProtectionHelper.GetDefaultAccentColorHex((ServerEnvironmentKind)Math.Clamp(cmbEnv.SelectedIndex, 0, 4)); RefreshSwatch(); };
        txtColor.TextChanged += (_, _) => RefreshSwatch();
        cmbEnv.SelectionChanged += (_, _) =>
        {
            var env = (ServerEnvironmentKind)Math.Clamp(cmbEnv.SelectedIndex, 0, 4);
            string curC = (txtColor.Text ?? "").Trim();
            if (string.IsNullOrEmpty(curC) || Enum.GetValues<ServerEnvironmentKind>().Any(e => string.Equals(ServerProtectionHelper.GetDefaultAccentColorHex(e), curC, StringComparison.OrdinalIgnoreCase)))
                txtColor.Text = ServerProtectionHelper.GetDefaultAccentColorHex(env);
            RefreshSwatch();
        };
        RefreshSwatch();
        var colorRow = new WrapPanel { Orientation = Orientation.Horizontal };
        colorRow.Children.Add(txtColor); colorRow.Children.Add(swatch); colorRow.Children.Add(btnResetColor);
        pnlEnv.Children.Add(new TextBlock { Text = T("site_dlg.color_label") }); pnlEnv.Children.Add(colorRow);
        var tabEnv = new TabItem { Header = T("site_dlg.tab_env"), Content = new ScrollViewer { Content = pnlEnv } };

        var pnlProt = new StackPanel { Spacing = 8, Margin = new Thickness(8) };
        var cmbProtect = new ComboBox { ItemsSource = new[] { T("protect.normal"), T("protect.strict_confirm"), T("protect.read_only") }, SelectedIndex = Math.Clamp((int)current.ProtectionLevel, 0, 2), HorizontalAlignment = HorizontalAlignment.Stretch };
        pnlProt.Children.Add(new TextBlock { Text = T("site_dlg.protect_label") }); pnlProt.Children.Add(cmbProtect);
        var chkReqBackup = MakeWrapCheckBox(T("site_dlg.require_backup"), isChecked: current.RequireUploadBackupOnOverwrite);
        pnlProt.Children.Add(chkReqBackup);
        var cmbUploadMode = new ComboBox
        {
            ItemsSource = new[] { T("upload_mode.standard_safe"), T("upload_mode.strict_safe"), T("upload_mode.direct_overwrite_fast") },
            SelectedIndex = Math.Clamp((int)current.UploadTransferMode, 0, 2),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        pnlProt.Children.Add(new TextBlock { Text = T("site_dlg.upload_mode_label") });
        pnlProt.Children.Add(cmbUploadMode);
        var lblDirectWarn = new TextBlock { Text = T("site_dlg.direct_overwrite_warn"), FontSize = 11, Foreground = theme.AccentWarning, TextWrapping = TextWrapping.Wrap, IsVisible = cmbUploadMode.SelectedIndex == 2 };
        pnlProt.Children.Add(lblDirectWarn);
        void SyncDirectMode()
        {
            bool allowDirect = cmbProtect.SelectedIndex == 0;
            if (!allowDirect && cmbUploadMode.SelectedIndex == 2) cmbUploadMode.SelectedIndex = 1;
            cmbUploadMode.IsEnabled = true;
            lblDirectWarn.IsVisible = allowDirect && cmbUploadMode.SelectedIndex == 2;
        }
        cmbProtect.SelectionChanged += (_, _) => SyncDirectMode();
        cmbUploadMode.SelectionChanged += (_, _) => SyncDirectMode();
        SyncDirectMode();
        pnlProt.Children.Add(new TextBlock { Text = T("site_dlg.protect_notice"), FontSize = 11, Foreground = theme.TextSecondary, TextWrapping = TextWrapping.Wrap });
        var tabProt = new TabItem { Header = T("site_dlg.tab_protect"), Content = new ScrollViewer { Content = pnlProt } };

        var pnlWs = new StackPanel { Spacing = 8, Margin = new Thickness(8) };
        var cmbLocalWs = new ComboBox { ItemsSource = new[] { T("ws.unrestricted"), T("ws.warn"), T("ws.block") }, SelectedIndex = Math.Clamp((int)current.LocalWorkspaceMode, 0, 2), HorizontalAlignment = HorizontalAlignment.Stretch };
        pnlWs.Children.Add(new TextBlock { Text = T("site_dlg.local_ws_mode") }); pnlWs.Children.Add(cmbLocalWs);

        var dirList = new ObservableCollection<string>((current.AllowedLocalWorkspaceDirs ?? new List<string>()).Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => d.Trim()));
        var lbLocalDirs = new ListBox { ItemsSource = dirList, Height = 96 };
        pnlWs.Children.Add(new TextBlock { Text = T("site_dlg.local_ws_extra") }); pnlWs.Children.Add(lbLocalDirs);

        var wsBtnRow = new WrapPanel { Orientation = Orientation.Horizontal };
        var btnAddCurLocal = MakeButton(T("site_dlg.add_current_local_btn"), theme); btnAddCurLocal.Margin = new Thickness(0, 0, 6, 4);
        var btnAddDir = MakeButton(T("site_dlg.add_folder_btn"), theme); btnAddDir.Margin = new Thickness(0, 0, 6, 4);
        var btnRemDir = MakeButton(T("site_dlg.remove_folder_btn"), theme); btnRemDir.Margin = new Thickness(0, 0, 0, 4);
        btnAddCurLocal.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(primaryLocalDir) && !dirList.Any(x => string.Equals(x, primaryLocalDir.Trim(), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
                dirList.Add(primaryLocalDir.Trim());
        };
        btnAddDir.Click += async (_, _) =>
        {
            var top = TopLevel.GetTopLevel(win);
            if (top?.StorageProvider == null) return;
            var picked = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = T("site_dlg.add_folder_btn"), AllowMultiple = false });
            string? path = picked.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path) && !dirList.Any(x => string.Equals(x, path.Trim(), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
                dirList.Add(path.Trim());
        };
        btnRemDir.Click += (_, _) => { if (lbLocalDirs.SelectedIndex >= 0 && lbLocalDirs.SelectedIndex < dirList.Count) dirList.RemoveAt(lbLocalDirs.SelectedIndex); };
        wsBtnRow.Children.Add(btnAddCurLocal); wsBtnRow.Children.Add(btnAddDir); wsBtnRow.Children.Add(btnRemDir);
        pnlWs.Children.Add(wsBtnRow);

        var cmbRemoteWs = new ComboBox { ItemsSource = new[] { T("ws.unrestricted"), T("ws.warn"), T("ws.block") }, SelectedIndex = Math.Clamp((int)current.RemoteWorkspaceMode, 0, 2), HorizontalAlignment = HorizontalAlignment.Stretch };
        pnlWs.Children.Add(new TextBlock { Text = T("site_dlg.remote_ws_mode") }); pnlWs.Children.Add(cmbRemoteWs);
        var txtRemoteWsRoot = new TextBox { Text = current.RemoteWorkspaceRoot ?? "", HorizontalAlignment = HorizontalAlignment.Stretch };
        var btnUseCurRem = MakeButton(T("site_dlg.set_current_remote_btn"), theme);
        btnUseCurRem.Margin = new Thickness(0, 4, 0, 0);
        btnUseCurRem.HorizontalAlignment = HorizontalAlignment.Left;
        btnUseCurRem.Click += (_, _) => txtRemoteWsRoot.Text = FtpTransferEngine.NormalizeRemotePath(string.IsNullOrWhiteSpace(primaryRemoteDir) ? "/" : primaryRemoteDir);
        pnlWs.Children.Add(new TextBlock { Text = T("site_dlg.remote_ws_root_label"), TextWrapping = TextWrapping.Wrap });
        pnlWs.Children.Add(txtRemoteWsRoot);
        pnlWs.Children.Add(btnUseCurRem);
        var tabWs = new TabItem { Header = T("site_dlg.tab_workspace"), Content = new ScrollViewer { Content = pnlWs } };

        var pnlCmp = new StackPanel { Spacing = 8, Margin = new Thickness(8) };
        var chkSyncDef = MakeWrapCheckBox(T("site_dlg.sync_default"), isChecked: current.EnableSyncBrowsing);
        pnlCmp.Children.Add(chkSyncDef);
        var cmbCaseMode = new ComboBox { ItemsSource = new[] { T("case_mode.auto"), T("case_mode.sensitive"), T("case_mode.insensitive") }, SelectedIndex = isAmazonS3 ? (int)FilenameCaseSensitivityMode.CaseSensitive : Math.Clamp((int)current.FilenameCaseSensitivity, 0, 2), IsEnabled = !isAmazonS3, HorizontalAlignment = HorizontalAlignment.Stretch };
        pnlCmp.Children.Add(new TextBlock { Text = T("site_dlg.case_mode_label") }); pnlCmp.Children.Add(cmbCaseMode);
        if (isAmazonS3) pnlCmp.Children.Add(new TextBlock { Text = T("site_dlg.s3_case_locked_note"), FontSize = 11, Foreground = theme.AccentWarning, TextWrapping = TextWrapping.Wrap });
        var tabCmp = new TabItem { Header = T("site_dlg.tab_compare"), Content = new ScrollViewer { Content = pnlCmp } };

        tabs.Items.Add(tabEnv); tabs.Items.Add(tabProt); tabs.Items.Add(tabWs); tabs.Items.Add(tabCmp);

        void Commit(bool saveNow)
        {
            string cText = (txtColor.Text ?? "").Trim();
            if (!string.IsNullOrEmpty(cText) && !ServerProtectionHelper.IsValidHexColor(cText)) { tabs.SelectedItem = tabEnv; lblErr.Text = T("site_dlg.invalid_color"); lblErr.IsVisible = true; return; }
            var chosenLocalWsMode = (WorkspaceBoundaryMode)Math.Clamp(cmbLocalWs.SelectedIndex, 0, 2);
            var chosenRemoteWsMode = (WorkspaceBoundaryMode)Math.Clamp(cmbRemoteWs.SelectedIndex, 0, 2);
            var parsedDirs = dirList.Select(x => x.Trim()).Where(x => !string.IsNullOrEmpty(x)).Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToList();
            string enteredRemoteWsRoot = (txtRemoteWsRoot.Text ?? "").Trim();
            if (chosenLocalWsMode != WorkspaceBoundaryMode.Unrestricted && !ServerProtectionHelper.HasValidLocalWorkspaceRoots(parsedDirs)) { tabs.SelectedItem = tabWs; lblErr.Text = T("site_dlg.workspace_root_required"); lblErr.IsVisible = true; return; }
            if (chosenRemoteWsMode != WorkspaceBoundaryMode.Unrestricted && string.IsNullOrWhiteSpace(enteredRemoteWsRoot)) { tabs.SelectedItem = tabWs; lblErr.Text = T("site_dlg.remote_ws_root_required"); lblErr.IsVisible = true; return; }
            result = new SiteProtectionDialogResult(
                Environment: (ServerEnvironmentKind)Math.Clamp(cmbEnv.SelectedIndex, 0, 4),
                AccentColorHex: string.IsNullOrEmpty(cText) ? "" : cText.ToUpperInvariant(),
                ProtectionLevel: (ServerProtectionLevel)Math.Clamp(cmbProtect.SelectedIndex, 0, 2),
                RequireUploadBackupOnOverwrite: chkReqBackup.IsChecked == true,
                EnableSyncBrowsing: chkSyncDef.IsChecked == true,
                LocalWorkspaceMode: chosenLocalWsMode,
                AllowedLocalWorkspaceDirs: parsedDirs,
                RemoteWorkspaceMode: chosenRemoteWsMode,
                RemoteWorkspaceRoot: string.IsNullOrWhiteSpace(enteredRemoteWsRoot) ? "" : FtpTransferEngine.NormalizeRemotePath(enteredRemoteWsRoot),
                FilenameCaseSensitivity: isAmazonS3 ? FilenameCaseSensitivityMode.CaseSensitive : (FilenameCaseSensitivityMode)Math.Clamp(cmbCaseMode.SelectedIndex, 0, 2),
                SaveBookmarkImmediately: saveNow,
                UploadTransferMode: (cmbProtect.SelectedIndex != 0 && cmbUploadMode.SelectedIndex == 2)
                    ? UploadTransferMode.StandardSafe
                    : (UploadTransferMode)Math.Clamp(cmbUploadMode.SelectedIndex, 0, 2));
            win.Close();
        }

        btnApplyOnly.Click += (_, _) => Commit(saveNow: false);
        btnApplySave.Click += (_, _) => Commit(saveNow: true);
        btnCancel.Margin = new Thickness(8, 0, 0, 6); btnApplyOnly.Margin = new Thickness(8, 0, 0, 6); btnApplySave.Margin = new Thickness(8, 0, 0, 6); btnBar.Children.Add(btnCancel); btnBar.Children.Add(btnApplyOnly); btnBar.Children.Add(btnApplySave);
        var footerStack = new StackPanel(); footerStack.Children.Add(lblErr); footerStack.Children.Add(btnBar);
        DockPanel.SetDock(footerStack, Dock.Bottom);
        root.Children.Add(lblHeader); root.Children.Add(footerStack); root.Children.Add(tabs);
        win.Content = root;
        await win.ShowDialog(owner);
        return result;
    }

    public static async Task ShowTransferFailureDetailDialogAsync(
        Window owner,
        string detailText,
        DesktopTheme theme,
        Action? onCopied = null)
    {
        var win = CreateBaseDialog(T("fail.detail_title"), 640, 360, theme, resizable: true, owner: owner);
        var root = new DockPanel { Margin = new Thickness(14) };

        var btnCopy = MakeButton(T("fail.copy_btn"), theme, theme.AccentPrimary);
        var btnClose = MakeButton(T("common.close"), theme);
        btnCopy.Click += async (_, _) =>
        {
            try
            {
                var top = TopLevel.GetTopLevel(win);
                if (top?.Clipboard != null)
                {
                    await top.Clipboard.SetTextAsync(detailText);
                    onCopied?.Invoke();
                }
            }
            catch { }
        };
        btnClose.Click += (_, _) => win.Close();
        var btnBar = CreateFooterButtonWrap(btnCopy, btnClose);
        DockPanel.SetDock(btnBar, Dock.Bottom);

        var txt = new TextBox
        {
            Text = detailText,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Background = theme.BgInput,
            Foreground = theme.TextPrimary,
            BorderBrush = theme.BorderBrush
        };
        ScrollViewer.SetVerticalScrollBarVisibility(txt, ScrollBarVisibility.Auto);

        root.Children.Add(btnBar);
        root.Children.Add(txt);
        win.Content = root;
        await win.ShowDialog(owner);
    }

    public static async Task<bool> ShowStrictUploadConfirmDialogAsync(
        Window owner,
        string title,
        string headerText,
        string bodyText,
        string confirmButtonText,
        string accentHex,
        DesktopTheme theme)
    {
        bool confirmed = false;
        var win = CreateBaseDialog(title, 640, 460, theme, resizable: true, owner: owner);

        IBrush accentBrush = ServerProtectionHelper.IsValidHexColor(accentHex)
            ? new SolidColorBrush(Color.Parse(accentHex))
            : theme.AccentDanger;

        var root = new DockPanel { Margin = new Thickness(14) };
        IBrush headerFg = new SolidColorBrush(Color.Parse(ServerProtectionHelper.SelectReadableForegroundHex(accentHex)));
        var headerBanner = new Border
        {
            Background = accentBrush,
            Padding = new Thickness(12, 8),
            CornerRadius = new CornerRadius(4),
            Child = MakeSelectableWrappedText(headerText, headerFg, FontWeight.Bold)
        };

        var btnCancel = MakeButton(T("common.cancel"), theme);
        var btnProceed = MakeButton(confirmButtonText, theme, accentBrush);
        btnProceed.Foreground = headerFg;
        btnProceed.FontWeight = FontWeight.Bold;
        btnCancel.Click += (_, _) => win.Close();
        btnProceed.Click += (_, _) => { confirmed = true; win.Close(); };
        var btnBar = CreateFooterButtonWrap(btnCancel, btnProceed);
        DockPanel.SetDock(btnBar, Dock.Bottom);

        // v2.6.35 (P2-04): 長いブックマーク名・接続先情報を含むヘッダーと本文を統合スクロール領域へ配置し、
        // 本文および下部操作ボタンの表示領域が圧迫されないようにする。
        var bodyStack = new StackPanel { Spacing = 10 };
        bodyStack.Children.Add(headerBanner);
        bodyStack.Children.Add(new Border
        {
            Background = theme.BgInput,
            BorderBrush = theme.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 8),
            Child = MakeSelectableWrappedText(bodyText, theme.TextPrimary)
        });

        root.Children.Add(btnBar);
        root.Children.Add(WrapInBodyScroll(bodyStack));
        win.Content = root;
        await win.ShowDialog(owner);
        return confirmed;
    }

    public sealed record UploadConfirmDialogResult(bool Confirmed, bool SkipFuture);
    public sealed record ExtractZipDialogResult(string DestinationFolderName, bool OverwriteExisting);

    public static async Task<UploadConfirmDialogResult> ShowUploadConfirmWithSkipOptionAsync(
        Window owner,
        string title,
        string headline,
        string detailsText,
        DesktopTheme theme,
        bool isOverwriteWarning)
    {
        var dlg = CreateBaseDialog(title, 620, 450, theme, resizable: true, owner: owner, minWidth: 440, minHeight: 300);
        var root = new DockPanel { Margin = new Thickness(16) };

        var lblHead = MakeSelectableWrappedText(
            headline,
            isOverwriteWarning ? theme.AccentWarning : theme.TextPrimary,
            FontWeight.Bold,
            fontSize: 14);

        var chkSkip = MakeWrapCheckBox(
            T("msg.upload_confirm_skip_future"),
            isChecked: false,
            foreground: theme.TextSecondary,
            margin: new Thickness(0, 6, 0, 2));

        var btnCancel = MakeButton(T("common.cancel"), theme);
        var btnOk = MakeButton(T("common.ok"), theme, isOverwriteWarning ? theme.AccentWarning : theme.AccentSuccess);
        btnCancel.Click += (_, _) => dlg.Close(new UploadConfirmDialogResult(false, false));
        btnOk.Click += (_, _) => dlg.Close(new UploadConfirmDialogResult(true, chkSkip.IsChecked == true));
        var btnPanel = CreateFooterButtonWrap(btnCancel, btnOk);
        DockPanel.SetDock(btnPanel, Dock.Bottom);

        // v2.6.35 (P2-04): 長いヘッダー・詳細本文・スキップ設定を統合スクロール領域へ配置し、
        // フッターの操作ボタン (OK / キャンセル) を常時固定表示する。
        var bodyStack = new StackPanel { Spacing = 10 };
        bodyStack.Children.Add(lblHead);
        bodyStack.Children.Add(new Border
        {
            Background = theme.BgSubPanel,
            BorderBrush = theme.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 8),
            Child = MakeSelectableWrappedText(detailsText, theme.TextPrimary)
        });
        bodyStack.Children.Add(chkSkip);

        root.Children.Add(btnPanel);
        root.Children.Add(WrapInBodyScroll(bodyStack));
        dlg.Content = root;

        return await dlg.ShowDialog<UploadConfirmDialogResult?>(owner) ?? new UploadConfirmDialogResult(false, false);
    }

    public static async Task<ExtractZipDialogResult?> ShowExtractZipDialogAsync(
        Window owner,
        string zipFilePath,
        string parentDir,
        string defaultFolderName,
        DesktopTheme theme)
    {
        var dlg = CreateBaseDialog(T("zip.dlg_title"), 580, 370, theme, resizable: true, owner: owner, minWidth: 420, minHeight: 280);
        var root = new DockPanel { Margin = new Thickness(16) };

        var stack = new StackPanel { Spacing = 8 };
        var lblSrc = new TextBlock { Text = T("zip.dlg_source", Path.GetFileName(zipFilePath)), FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap };
        var lblFolder = new TextBlock { Text = T("zip.dlg_folder_label") };
        var txtFolder = new TextBox { Text = defaultFolderName, Background = theme.BgInput, Foreground = theme.TextPrimary };
        var lblPreview = new TextBlock { Foreground = theme.TextSecondary, FontSize = 11, TextWrapping = TextWrapping.Wrap };
        var lblNote = new TextBlock { Text = T("zip.dlg_note"), Foreground = theme.TextSecondary, FontSize = 11, TextWrapping = TextWrapping.Wrap };
        var chkOverwrite = MakeWrapCheckBox(T("zip.dlg_overwrite"), isChecked: false);

        void UpdatePreview()
        {
            string n = (txtFolder.Text ?? "").Trim();
            lblPreview.Text = T("zip.dlg_dest_preview", string.IsNullOrEmpty(n) ? parentDir : Path.Combine(parentDir, n));
        }
        txtFolder.TextChanged += (_, _) => UpdatePreview();
        UpdatePreview();

        stack.Children.Add(lblSrc);
        stack.Children.Add(lblFolder);
        stack.Children.Add(txtFolder);
        stack.Children.Add(lblPreview);
        stack.Children.Add(lblNote);
        stack.Children.Add(chkOverwrite);

        var btnCancel = MakeButton(T("common.cancel"), theme);
        var btnExtract = MakeButton(T("zip.dlg_extract_btn"), theme, theme.AccentPrimary);
        var btnPanel = CreateFooterButtonWrap(btnCancel, btnExtract);
        btnCancel.Click += (_, _) => dlg.Close(null);
        btnExtract.Click += async (_, _) =>
        {
            string chosen = (txtFolder.Text ?? "").Trim();
            if (string.IsNullOrWhiteSpace(chosen))
            {
                await ShowMessageAsync(dlg, T("zip.dlg_title"), T("zip.err_folder_required"), theme);
                return;
            }
            try
            {
                string resolved = LocalZipExtractor.ResolveSafeDestinationDirectory(parentDir, chosen);
                if (Directory.Exists(resolved))
                {
                    bool proceed = await ShowConfirmAsync(dlg, T("zip.dlg_title"), T("zip.confirm_existing_dir", chosen), theme);
                    if (!proceed) return;
                }
                dlg.Close(new ExtractZipDialogResult(chosen, chkOverwrite.IsChecked == true));
            }
            catch (Exception ex)
            {
                await ShowMessageAsync(dlg, T("zip.dlg_title"), ex.Message, theme);
            }
        };
        DockPanel.SetDock(btnPanel, Dock.Bottom);

        root.Children.Add(btnPanel);
        root.Children.Add(WrapInBodyScroll(stack));
        dlg.Content = root;

        return await dlg.ShowDialog<ExtractZipDialogResult?>(owner);
    }

    public static async Task<(bool Canceled, LocalZipExtractResult? Result, Exception? Error)> RunExtractZipWithProgressDialogAsync(
        Window owner,
        string zipFilePath,
        string destinationFolderName,
        bool overwriteExistingFiles,
        DesktopTheme theme)
    {
        using var cts = new CancellationTokenSource();
        var dlg = CreateBaseDialog(T("zip.progress_title"), 540, 250, theme, resizable: true, owner: owner, minWidth: 380, minHeight: 220);
        var root = new DockPanel { Margin = new Thickness(16) };

        var lblStatus = new TextBlock
        {
            Text = T("zip.progress_preparing"),
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };

        var btnCancel = MakeButton(T("common.cancel"), theme, theme.AccentDanger);
        btnCancel.Click += (_, _) =>
        {
            btnCancel.IsEnabled = false;
            cts.Cancel();
        };
        var btnPanel = CreateFooterButtonWrap(btnCancel);
        DockPanel.SetDock(btnPanel, Dock.Bottom);

        var progBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            IsIndeterminate = true,
            Height = 16,
            Margin = new Thickness(0, 10, 0, 2)
        };
        DockPanel.SetDock(progBar, Dock.Bottom);

        // v2.6.32 / v2.6.35 (P2-04 / P2-06): 進捗サマリーと長い処理中ファイル名を統合スクロール領域へ収め、
        // 極小画面でもプログレスバーとキャンセルボタンを確実に下部固定表示する。
        var txtCurrentEntry = MakeSelectableWrappedText(Path.GetFileName(zipFilePath), theme.TextSecondary);
        var progBody = new StackPanel { Spacing = 8 };
        progBody.Children.Add(lblStatus);
        progBody.Children.Add(new Border
        {
            Background = theme.BgSubPanel,
            BorderBrush = theme.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 6),
            MinHeight = 42,
            Child = txtCurrentEntry
        });

        root.Children.Add(btnPanel);
        root.Children.Add(progBar);
        root.Children.Add(WrapInBodyScroll(progBody));
        dlg.Content = root;

        bool canceled = false;
        LocalZipExtractResult? result = null;
        Exception? error = null;

        var progress = new Progress<LocalZipExtractProgress>(p =>
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (p.TotalFiles > 0)
                {
                    progBar.IsIndeterminate = false;
                    progBar.Maximum = Math.Max(1, p.TotalFiles);
                    progBar.Value = Math.Clamp(p.ProcessedFiles, 0, p.TotalFiles);
                }
                string entryDisplay = string.IsNullOrWhiteSpace(p.CurrentEntryName) ? "" : p.CurrentEntryName;
                lblStatus.Text = T("zip.progress_status", p.ProcessedFiles, p.TotalFiles, ThemePalette.FormatBytes(p.ExtractedBytes), ThemePalette.FormatBytes(p.TotalDeclaredBytes), "").TrimEnd(' ', '-', '—', ':');
                txtCurrentEntry.Text = entryDisplay;
            });
        });

        dlg.Opened += async (_, _) =>
        {
            try
            {
                result = await LocalZipExtractor.ExtractToSubfolderAsync(
                    zipFilePath,
                    destinationFolderName,
                    overwriteExistingFiles: overwriteExistingFiles,
                    ct: cts.Token,
                    progress: progress);
            }
            catch (LocalZipExtractCanceledException zipCancelEx)
            {
                canceled = true;
                error = zipCancelEx;
            }
            catch (OperationCanceledException)
            {
                canceled = true;
            }
            catch (Exception ex)
            {
                error = ex;
            }
            finally
            {
                dlg.Close();
            }
        };

        await dlg.ShowDialog(owner);
        return (canceled, result, error);
    }
}
