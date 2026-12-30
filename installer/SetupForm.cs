using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace FTPDX.Setup;

internal record SetupTheme(
    bool IsDark,
    Color BgWindow,
    Color BgCard,
    Color BgSubPanel,
    Color BgHeaderStart,
    Color BgHeaderEnd,
    Color BgInput,
    Color BgBadge,
    Color TextPrimary,
    Color TextSecondary,
    Color TextMuted,
    Color AccentPrimary,
    Color AccentSuccess,
    Color AccentDanger,
    Color AccentWarning,
    Color BorderColor,
    Color BorderSubtle,
    Color ButtonBg,
    Color ButtonHover,
    Color RowHover
);

internal static class SetupVisuals
{
    public static readonly SetupTheme Light = new(
        IsDark: false,
        BgWindow: Color.FromArgb(240, 244, 249),
        BgCard: Color.FromArgb(255, 255, 255),
        BgSubPanel: Color.FromArgb(246, 248, 252),
        BgHeaderStart: Color.FromArgb(232, 240, 252),
        BgHeaderEnd: Color.FromArgb(245, 248, 255),
        BgInput: Color.FromArgb(255, 255, 255),
        BgBadge: Color.FromArgb(219, 234, 254),
        TextPrimary: Color.FromArgb(22, 30, 46),
        TextSecondary: Color.FromArgb(88, 102, 124),
        TextMuted: Color.FromArgb(124, 138, 160),
        AccentPrimary: Color.FromArgb(37, 99, 235),
        AccentSuccess: Color.FromArgb(22, 163, 74),
        AccentDanger: Color.FromArgb(220, 38, 38),
        AccentWarning: Color.FromArgb(217, 119, 6),
        BorderColor: Color.FromArgb(203, 213, 225),
        BorderSubtle: Color.FromArgb(226, 232, 240),
        ButtonBg: Color.FromArgb(244, 247, 251),
        ButtonHover: Color.FromArgb(226, 234, 245),
        RowHover: Color.FromArgb(242, 247, 255)
    );

    public static readonly SetupTheme Dark = new(
        IsDark: true,
        BgWindow: Color.FromArgb(20, 22, 28),
        BgCard: Color.FromArgb(29, 32, 41),
        BgSubPanel: Color.FromArgb(35, 39, 49),
        BgHeaderStart: Color.FromArgb(30, 38, 56),
        BgHeaderEnd: Color.FromArgb(24, 28, 38),
        BgInput: Color.FromArgb(43, 47, 59),
        BgBadge: Color.FromArgb(37, 54, 86),
        TextPrimary: Color.FromArgb(236, 240, 246),
        TextSecondary: Color.FromArgb(156, 166, 182),
        TextMuted: Color.FromArgb(120, 130, 148),
        AccentPrimary: Color.FromArgb(59, 130, 246),
        AccentSuccess: Color.FromArgb(34, 197, 94),
        AccentDanger: Color.FromArgb(239, 68, 68),
        AccentWarning: Color.FromArgb(245, 158, 11),
        BorderColor: Color.FromArgb(56, 62, 77),
        BorderSubtle: Color.FromArgb(46, 52, 66),
        ButtonBg: Color.FromArgb(48, 54, 68),
        ButtonHover: Color.FromArgb(63, 71, 89),
        RowHover: Color.FromArgb(37, 43, 56)
    );

    public static GraphicsPath CreateRoundedRect(RectangleF bounds, float radius)
    {
        float w = Math.Max(2f, bounds.Width);
        float h = Math.Max(2f, bounds.Height);
        float r = Math.Max(1f, Math.Min(radius, Math.Min(w, h) / 2f));
        float d = r * 2f;

        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.X + w - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.X + w - d, bounds.Y + h - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Y + h - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public static Bitmap CreateBrandEmblem(bool uninstallMode, int size = 48)
    {
        int dim = Math.Clamp(size, 24, 144);
        if (!uninstallMode)
        {
            try
            {
                using var s = typeof(SetupVisuals).Assembly.GetManifestResourceStream("FTPDX.Setup.assets.logo_icon.png");
                if (s != null)
                {
                    using var src = Image.FromStream(s);
                    var embeddedBmp = new Bitmap(dim, dim);
                    using var eg = Graphics.FromImage(embeddedBmp);
                    eg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    eg.SmoothingMode = SmoothingMode.AntiAlias;
                    eg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    eg.Clear(Color.Transparent);
                    eg.DrawImage(src, 0, 0, dim, dim);
                    return embeddedBmp;
                }
            }
            catch { }
        }
        var bmp = new Bitmap(dim, dim);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);
        g.ScaleTransform(dim / 48f, dim / 48f);

        Color c1 = uninstallMode ? Color.FromArgb(239, 68, 68) : Color.FromArgb(37, 99, 235);
        Color c2 = uninstallMode ? Color.FromArgb(185, 28, 28) : Color.FromArgb(29, 78, 216);

        var rect = new RectangleF(2, 2, 44, 44);
        using var bgPath = CreateRoundedRect(rect, 12);
        using var bgBrush = new LinearGradientBrush(rect, c1, c2, 135f);
        g.FillPath(bgBrush, bgPath);

        var glossRect = new RectangleF(3, 3, 42, 20);
        using var glossPath = CreateRoundedRect(glossRect, 11);
        using var glossBrush = new LinearGradientBrush(
            glossRect,
            Color.FromArgb(52, 255, 255, 255),
            Color.FromArgb(0, 255, 255, 255),
            90f);
        g.FillPath(glossBrush, glossPath);

        using var pen = new Pen(Color.White, 2.8f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };

        if (!uninstallMode)
        {
            g.DrawLine(pen, 13, 18, 35, 18);
            g.DrawLine(pen, 29, 12.5f, 35, 18);
            g.DrawLine(pen, 29, 23.5f, 35, 18);

            g.DrawLine(pen, 35, 30, 13, 30);
            g.DrawLine(pen, 19, 24.5f, 13, 30);
            g.DrawLine(pen, 19, 35.5f, 13, 30);
        }
        else
        {
            g.DrawLine(pen, 15, 16, 33, 16);
            g.DrawLine(pen, 20, 12.5f, 28, 12.5f);
            g.DrawRectangle(pen, 17, 16, 14, 18);
            using var innerPen = new Pen(Color.FromArgb(235, 255, 255, 255), 2.1f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round
            };
            g.DrawLine(innerPen, 21.5f, 20.5f, 21.5f, 29.5f);
            g.DrawLine(innerPen, 26.5f, 20.5f, 26.5f, 29.5f);
        }

        return bmp;
    }

    public static Bitmap CreateSunIcon(bool isDarkTheme, bool isActive, int size = 16)
    {
        int dim = Math.Clamp(size, 16, 48);
        var bmp = new Bitmap(dim, dim);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);
        if (dim != 16) g.ScaleTransform(dim / 16f, dim / 16f);

        Color sunColor = isActive
            ? Color.FromArgb(234, 148, 12)
            : (isDarkTheme ? Color.FromArgb(172, 182, 198) : Color.FromArgb(135, 148, 168));
        Color coreColor = isActive ? Color.FromArgb(250, 192, 36) : sunColor;

        using var rayPen = new Pen(sunColor, 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        using var coreBrush = new SolidBrush(coreColor);
        using var corePen = new Pen(sunColor, 1.1f);

        float cx = 7.5f, cy = 7.5f;
        for (int i = 0; i < 8; i++)
        {
            double rad = i * Math.PI / 4.0;
            g.DrawLine(
                rayPen,
                cx + (float)(Math.Cos(rad) * 4.7),
                cy + (float)(Math.Sin(rad) * 4.7),
                cx + (float)(Math.Cos(rad) * 6.8),
                cy + (float)(Math.Sin(rad) * 6.8));
        }
        g.FillEllipse(coreBrush, cx - 3.1f, cy - 3.1f, 6.2f, 6.2f);
        g.DrawEllipse(corePen, cx - 3.1f, cy - 3.1f, 6.2f, 6.2f);
        return bmp;
    }

    public static Bitmap CreateMoonIcon(bool isDarkTheme, bool isActive, int size = 16)
    {
        int dim = Math.Clamp(size, 16, 48);
        var bmp = new Bitmap(dim, dim);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);
        if (dim != 16) g.ScaleTransform(dim / 16f, dim / 16f);

        Color moonColor = isActive
            ? Color.FromArgb(147, 197, 253)
            : (isDarkTheme ? Color.FromArgb(172, 182, 198) : Color.FromArgb(75, 92, 122));

        using var brush = new SolidBrush(moonColor);
        g.FillEllipse(brush, 2.2f, 2.0f, 11.4f, 11.4f);

        g.CompositingMode = CompositingMode.SourceCopy;
        using var erase = new SolidBrush(Color.Transparent);
        g.FillEllipse(erase, 6.0f, 0.8f, 9.6f, 9.6f);

        g.CompositingMode = CompositingMode.SourceOver;
        if (isActive)
        {
            using var starBrush = new SolidBrush(Color.FromArgb(250, 204, 21));
            g.FillEllipse(starBrush, 11.0f, 3.0f, 2.4f, 2.4f);
        }
        return bmp;
    }

    public static Bitmap CreateGlobeIcon(bool isDarkTheme, int size = 16)
    {
        int dim = Math.Clamp(size, 16, 48);
        var bmp = new Bitmap(dim, dim);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);
        if (dim != 16) g.ScaleTransform(dim / 16f, dim / 16f);

        Color stroke = isDarkTheme ? Color.FromArgb(147, 197, 253) : Color.FromArgb(37, 99, 235);
        using var pen = new Pen(stroke, 1.25f);
        using var thinPen = new Pen(stroke, 1.0f);

        g.DrawEllipse(pen, 2f, 2f, 11.5f, 11.5f);
        g.DrawEllipse(thinPen, 5.0f, 2f, 5.5f, 11.5f);
        g.DrawLine(thinPen, 2.2f, 7.75f, 13.3f, 7.75f);
        g.DrawArc(thinPen, 3.2f, 3.4f, 9.1f, 3.0f, 15, 150);
        g.DrawArc(thinPen, 3.2f, 9.1f, 9.1f, 3.0f, 195, 150);
        return bmp;
    }

    public static Bitmap CreateCompleteIcon(Color accent, int size = 56)
    {
        int dim = Math.Clamp(size, 32, 144);
        var bmp = new Bitmap(dim, dim);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);
        g.ScaleTransform(dim / 56f, dim / 56f);

        using var haloBrush = new SolidBrush(Color.FromArgb(34, accent));
        g.FillEllipse(haloBrush, 2, 2, 52, 52);

        using var circleBrush = new SolidBrush(accent);
        g.FillEllipse(circleBrush, 9, 9, 38, 38);

        using var checkPen = new Pen(Color.White, 3.6f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };
        g.DrawLines(checkPen, new[]
        {
            new PointF(19.5f, 28.5f),
            new PointF(25.5f, 34.5f),
            new PointF(37.0f, 22.0f)
        });
        return bmp;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static Icon CreateWindowIcon(bool uninstallMode)
    {
        if (!uninstallMode)
        {
            try
            {
                using var s = typeof(SetupVisuals).Assembly.GetManifestResourceStream("FTPDX.Setup.assets.favicon.ico");
                if (s != null) return new Icon(s);
            }
            catch { }
        }
        using var bmp = CreateBrandEmblem(uninstallMode, 32);
        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    public static void ApplyDarkTitleBar(IntPtr hwnd, bool useDark)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            int val = useDark ? 1 : 0;
            const int DwmwaUseImmersiveDarkMode = 20;
            const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
            if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref val, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref val, sizeof(int));
            }
        }
        catch { }
    }
}

internal sealed class PillLabel : Control
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color PillBackColor { get; set; } = Color.FromArgb(219, 234, 254);
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color PillForeColor { get; set; } = Color.FromArgb(37, 99, 235);

    public PillLabel()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw |
            ControlStyles.SupportsTransparentBackColor |
            ControlStyles.UserPaint,
            true);
        AutoSize = true;
        BackColor = Color.Transparent;
        Padding = new Padding(10, 3, 10, 3);
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        string text = string.IsNullOrEmpty(Text) ? " " : Text;
        Size textSize = TextRenderer.MeasureText(
            text,
            Font,
            new Size(int.MaxValue, int.MaxValue),
            TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
        int extraW = Math.Max(4, (int)Math.Round(4.0 * DeviceDpi / 96.0));
        return new Size(
            textSize.Width + Padding.Horizontal + extraW,
            textSize.Height + Padding.Vertical);
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        if (AutoSize) Size = GetPreferredSize(Size.Empty);
        Invalidate();
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        if (AutoSize) Size = GetPreferredSize(Size.Empty);
        Invalidate();
    }

    protected override void OnPaddingChanged(EventArgs e)
    {
        base.OnPaddingChanged(e);
        if (AutoSize) Size = GetPreferredSize(Size.Empty);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (Width <= 2 || Height <= 2) return;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using var path = SetupVisuals.CreateRoundedRect(rect, Height / 2f);
        using var fill = new SolidBrush(PillBackColor);
        g.FillPath(fill, path);

        TextRenderer.DrawText(
            g,
            Text,
            Font,
            ClientRectangle,
            PillForeColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
    }
}

internal sealed class RoundedCardPanel : Panel
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color CardBackColor { get; set; } = Color.White;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color CardBorderColor { get; set; } = Color.FromArgb(203, 213, 225);
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int CornerRadius { get; set; } = 10;

    public RoundedCardPanel()
    {
        DoubleBuffered = true;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw |
            ControlStyles.UserPaint,
            true);
        Padding = new Padding(16, 13, 16, 13);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (Width <= 2 || Height <= 2) return;

        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using var path = SetupVisuals.CreateRoundedRect(rect, CornerRadius);
        using var fill = new SolidBrush(CardBackColor);
        using var border = new Pen(CardBorderColor, 1f);
        g.FillPath(fill, path);
        g.DrawPath(border, path);
    }
}

internal sealed class SmoothProgressBar : Control
{
    private int _value;
    private bool _indeterminate;
    private float _marqueeOffset;
    private readonly System.Windows.Forms.Timer _animTimer;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color TrackColor { get; set; } = Color.FromArgb(226, 232, 240);
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color FillStartColor { get; set; } = Color.FromArgb(37, 99, 235);
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color FillEndColor { get; set; } = Color.FromArgb(59, 130, 246);

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int Value
    {
        get => _value;
        set
        {
            int clamped = Math.Clamp(value, 0, 100);
            if (_value != clamped)
            {
                _value = clamped;
                Invalidate();
            }
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Indeterminate
    {
        get => _indeterminate;
        set
        {
            if (_indeterminate == value) return;
            _indeterminate = value;
            if (_indeterminate) _animTimer.Start();
            else _animTimer.Stop();
            Invalidate();
        }
    }

    public SmoothProgressBar()
    {
        DoubleBuffered = true;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw |
            ControlStyles.UserPaint,
            true);
        Height = 14;
        _animTimer = new System.Windows.Forms.Timer { Interval = 24 };
        _animTimer.Tick += (_, _) =>
        {
            _marqueeOffset += 0.035f;
            if (_marqueeOffset > 1.35f) _marqueeOffset = -0.35f;
            Invalidate();
        };
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (Width <= 4 || Height <= 4) return;

        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? Color.White);

        var trackRect = new RectangleF(0.5f, 1.5f, Width - 1.5f, Height - 3f);
        float radius = trackRect.Height / 2f;

        using var trackPath = SetupVisuals.CreateRoundedRect(trackRect, radius);
        using var trackBrush = new SolidBrush(TrackColor);
        g.FillPath(trackBrush, trackPath);

        if (_indeterminate)
        {
            g.SetClip(trackPath);
            float segW = Math.Max(12f, trackRect.Width * 0.34f);
            float segX = _marqueeOffset * trackRect.Width;
            var segRect = new RectangleF(segX, trackRect.Y, segW, trackRect.Height);
            using var segPath = SetupVisuals.CreateRoundedRect(segRect, radius);
            using var segBrush = new LinearGradientBrush(segRect, FillStartColor, FillEndColor, 0f);
            g.FillPath(segBrush, segPath);
            g.ResetClip();
        }
        else if (_value > 0)
        {
            float fillW = trackRect.Width * (_value / 100f);
            if (fillW >= 2f)
            {
                g.SetClip(trackPath);
                var fillRect = new RectangleF(trackRect.X, trackRect.Y, Math.Max(trackRect.Height, fillW), trackRect.Height);
                using var fillPath = SetupVisuals.CreateRoundedRect(fillRect, radius);
                using var fillBrush = new LinearGradientBrush(fillRect, FillStartColor, FillEndColor, 0f);
                g.FillPath(fillBrush, fillPath);
                g.ResetClip();
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _animTimer.Dispose();
        base.Dispose(disposing);
    }
}

internal sealed class StepIndicatorBar : Control
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string[] StepLabels { get; set; } = { "設定", "インストール", "完了" };
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int ActiveStep { get; set; }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public SetupTheme Theme { get; set; } = SetupVisuals.Light;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color AccentColor { get; set; } = SetupVisuals.Light.AccentPrimary;

    public StepIndicatorBar()
    {
        DoubleBuffered = true;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw |
            ControlStyles.UserPaint,
            true);
        Height = 44;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (Width <= 10 || Height <= 10) return;

        float scale = Math.Max(1f, DeviceDpi / 96f);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.Clear(Theme.BgSubPanel);

        using var bottomPen = new Pen(Theme.BorderSubtle, Math.Max(1f, scale * 0.75f));
        g.DrawLine(bottomPen, 0, Height - 1, Width, Height - 1);

        int count = Math.Max(1, StepLabels.Length);
        float padX = 24f * scale;
        float circleD = 22f * scale;
        float gapCircleText = 8f * scale;
        float gapLine = 14f * scale;
        float cy = Height / 2f;

        using var boldFont = new Font(Font, FontStyle.Bold);
        using var numFont = new Font(Font.FontFamily, 8.2f, FontStyle.Bold);

        var textWidths = new float[count];
        float totalContentW = 0f;
        for (int i = 0; i < count; i++)
        {
            var f = i == ActiveStep ? boldFont : Font;
            var sz = TextRenderer.MeasureText(
                g,
                StepLabels[i],
                f,
                new Size(int.MaxValue, Height),
                TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
            textWidths[i] = sz.Width;
            totalContentW += circleD + gapCircleText + textWidths[i];
        }

        float usableW = Math.Max(100f, Width - padX * 2f);
        float connectorSpace = count > 1
            ? Math.Max(20f * scale, (usableW - totalContentW) / (count - 1))
            : 0f;

        float curX = padX;
        for (int i = 0; i < count; i++)
        {
            bool isDone = i < ActiveStep;
            bool isCurrent = i == ActiveStep;

            var circleRect = new RectangleF(curX, cy - circleD / 2f, circleD, circleD);
            Color circleFill = isDone
                ? Theme.AccentSuccess
                : (isCurrent ? AccentColor : Theme.BgCard);
            Color circleBorder = isDone
                ? Theme.AccentSuccess
                : (isCurrent ? AccentColor : Theme.BorderColor);

            using (var b = new SolidBrush(circleFill))
                g.FillEllipse(b, circleRect);
            using (var p = new Pen(circleBorder, Math.Max(1.2f, 1.3f * scale)))
                g.DrawEllipse(p, circleRect);

            string badgeText = isDone ? "✓" : (i + 1).ToString();
            Color numColor = (isDone || isCurrent) ? Color.White : Theme.TextMuted;
            TextRenderer.DrawText(
                g,
                badgeText,
                numFont,
                Rectangle.Round(circleRect),
                numColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);

            float textX = circleRect.Right + gapCircleText;
            var labelRect = new Rectangle((int)Math.Round(textX), 0, (int)Math.Ceiling(textWidths[i] + 4f * scale), Height);
            Color lblColor = isCurrent ? Theme.TextPrimary : (isDone ? Theme.TextSecondary : Theme.TextMuted);
            TextRenderer.DrawText(
                g,
                StepLabels[i],
                isCurrent ? boldFont : Font,
                labelRect,
                lblColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);

            float stepEnd = textX + textWidths[i];
            if (i < count - 1)
            {
                float lineX1 = stepEnd + gapLine;
                float nextStart = stepEnd + connectorSpace;
                float lineX2 = nextStart - gapLine;
                if (lineX2 > lineX1 + 4f * scale)
                {
                    using var connPen = new Pen(
                        isDone ? Theme.AccentSuccess : Theme.BorderColor,
                        Math.Max(1.5f, 1.6f * scale))
                    {
                        StartCap = LineCap.Round,
                        EndCap = LineCap.Round
                    };
                    g.DrawLine(connPen, lineX1, cy, lineX2, cy);
                }
                curX = nextStart;
            }
        }
    }
}

public class SetupForm : Form
{
    private enum SetupStage { Configure, Running, Completed }

    private readonly bool _uninstallMode;
    private readonly bool _hasPayload;
    private readonly long _estimatedRequiredBytes;
    private bool _isJapanese;
    private bool _isDarkTheme;
    private bool _isBusy;
    private bool _hasInitialSized;
    private SetupStage _stage = SetupStage.Configure;
    private string _completedInstallDir = "";
    private UninstallOutcome? _uninstallOutcome;
    private bool _launchOnFinish;

    private SetupTheme Theme => _isDarkTheme ? SetupVisuals.Dark : SetupVisuals.Light;
    private Color ActiveAccent => _uninstallMode ? Theme.AccentDanger : Theme.AccentPrimary;
    private double DpiScale => Math.Max(1.0, DeviceDpi / 96.0);
    private int S(int logicalPx) => (int)Math.Round(logicalPx * DpiScale);
    private Padding SPad(int l, int t, int r, int b) => new(S(l), S(t), S(r), S(b));

    private Font? _titleFont;
    private Font? _sectionFont;
    private Font? _boldFont;
    private Font? _smallFont;
    private Font? _monoFont;
    private Bitmap? _emblemBitmap;
    private Bitmap? _completeBitmap;
    private Bitmap? _sunBitmap;
    private Bitmap? _moonBitmap;
    private Bitmap? _globeBitmap;
    private Icon? _windowIcon;
    private readonly ToolTip _toolTip = new() { AutoPopDelay = 5000, InitialDelay = 300, ReshowDelay = 100 };

    // Header & chrome
    private readonly Panel _headerPanel = new() { Dock = DockStyle.Top, AutoSize = false };
    private TableLayoutPanel _headerGrid = null!;
    private readonly PictureBox _picEmblem = new() { SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Transparent };
    private readonly Label _lblTitle = new() { AutoSize = true, BackColor = Color.Transparent };
    private readonly PillLabel _lblVersionBadge = new();
    private readonly PillLabel _lblModeBadge = new();
    private readonly Label _lblSubtitle = new() { AutoSize = true, BackColor = Color.Transparent };
    private readonly Button _btnThemeLight = new();
    private readonly Button _btnThemeDark = new();
    private readonly Button _btnLang = new() { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
    private readonly StepIndicatorBar _stepBar = new() { Dock = DockStyle.Top };

    private readonly Panel _contentHost = new() { Dock = DockStyle.Fill, AutoScroll = true };
    private readonly Panel _footerPanel = new() { Dock = DockStyle.Bottom, AutoSize = false };
    private TableLayoutPanel _footerGrid = null!;
    private FlowLayoutPanel _footerButtons = null!;
    private readonly Label _lblFooterHint = new() { AutoSize = true, BackColor = Color.Transparent };
    private readonly Button _btnSecondary = new() { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
    private readonly Button _btnPrimary = new() { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
    private (int Left, int Top, int Width, int Height, int Dpi)? _lastMonitorSig;
    private bool _isFittingBounds;

    // Stage 1: Configure (Install)
    private readonly TableLayoutPanel _pageConfigureInstall = new() { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, RowCount = 3, Margin = Padding.Empty, Padding = Padding.Empty };
    private readonly RoundedCardPanel _cardDir = new() { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
    private readonly Label _lblDirCaption = new() { AutoSize = true, BackColor = Color.Transparent };
    private readonly TextBox _txtInstallDir = new() { BorderStyle = BorderStyle.FixedSingle, Dock = DockStyle.Fill };
    private readonly Button _btnBrowse = new() { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
    private readonly Button _btnResetDir = new() { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
    private readonly Label _lblDirStatus = new() { AutoSize = true, BackColor = Color.Transparent };

    private readonly RoundedCardPanel _cardOptions = new() { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
    private readonly Label _lblOptionsCaption = new() { AutoSize = true, BackColor = Color.Transparent };
    private readonly CheckBox _chkDesktop = new() { AutoSize = true, Checked = true, BackColor = Color.Transparent };
    private readonly Label _lblDesktopHint = new() { AutoSize = true, BackColor = Color.Transparent };
    private readonly CheckBox _chkStartMenu = new() { AutoSize = true, Checked = true, BackColor = Color.Transparent };
    private readonly Label _lblStartMenuHint = new() { AutoSize = true, BackColor = Color.Transparent };
    private readonly CheckBox _chkStartup = new() { AutoSize = true, Checked = false, BackColor = Color.Transparent };
    private readonly Label _lblStartupHint = new() { AutoSize = true, BackColor = Color.Transparent };
    private readonly CheckBox _chkLaunchAfter = new() { AutoSize = true, Checked = true, BackColor = Color.Transparent };
    private readonly Label _lblLaunchHint = new() { AutoSize = true, BackColor = Color.Transparent };
    private readonly Label _lblPortableNote = new() { AutoSize = true, BackColor = Color.Transparent };

    // Stage 1: Configure (Uninstall)
    private readonly TableLayoutPanel _pageConfigureUninstall = new() { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty, Padding = Padding.Empty };
    private readonly RoundedCardPanel _cardUninstallTarget = new() { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
    private readonly Label _lblUninstallCaption = new() { AutoSize = true, BackColor = Color.Transparent };
    private readonly Label _lblUninstallDesc = new() { AutoSize = true, BackColor = Color.Transparent };
    private readonly Panel _pnlUninstallDirBox = new() { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
    private readonly Label _lblUninstallDir = new() { AutoSize = true, BackColor = Color.Transparent };

    private readonly RoundedCardPanel _cardUninstallData = new() { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
    private readonly Label _lblUninstallDataCaption = new() { AutoSize = true, BackColor = Color.Transparent };
    private readonly CheckBox _chkRemoveUserData = new() { AutoSize = true, Checked = false, BackColor = Color.Transparent };
    private readonly Label _lblRemoveUserDataHint = new() { AutoSize = true, BackColor = Color.Transparent };
    private readonly Label _lblUninstallSafeNote = new() { AutoSize = true, BackColor = Color.Transparent };

    // Stage 2: Running
    private readonly Panel _pageRunning = new() { Dock = DockStyle.Fill, Padding = Padding.Empty };
    private readonly RoundedCardPanel _cardProgress = new() { Dock = DockStyle.Fill };
    private readonly Label _lblProgressHeading = new() { AutoSize = true, BackColor = Color.Transparent };
    private readonly Label _lblProgressPercent = new() { AutoSize = true, BackColor = Color.Transparent };
    private readonly SmoothProgressBar _progressBar = new() { Dock = DockStyle.Fill };
    private readonly Label _lblProgressDetail = new() { AutoSize = true, BackColor = Color.Transparent };
    private readonly TextBox _txtLog = new()
    {
        Dock = DockStyle.Fill,
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Vertical,
        BorderStyle = BorderStyle.FixedSingle,
        WordWrap = false
    };

    // Stage 3: Completed
    private readonly Panel _pageCompleted = new() { Dock = DockStyle.Fill, Padding = Padding.Empty };
    private readonly RoundedCardPanel _cardCompleted = new() { Dock = DockStyle.Fill };
    private readonly PictureBox _picComplete = new() { SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Transparent };
    private readonly Label _lblCompleteTitle = new() { AutoSize = true, BackColor = Color.Transparent };
    private readonly Label _lblCompleteBody = new() { AutoSize = true, BackColor = Color.Transparent };
    private readonly Label _lblCompletePathCaption = new() { AutoSize = true, BackColor = Color.Transparent };
    private readonly Panel _pnlCompletePathBox = new() { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
    private readonly Label _lblCompletePath = new() { AutoSize = true, BackColor = Color.Transparent };
    private readonly Button _btnOpenFolder = new() { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
    private readonly CheckBox _chkFinishLaunch = new() { AutoSize = true, Checked = true, BackColor = Color.Transparent };

    private readonly List<TableLayoutPanel> _optionRows = new();
    private readonly List<Label> _optionHintLabels = new();

    public SetupForm(bool uninstallMode, bool isJapanese)
    {
        _uninstallMode = uninstallMode;
        _isJapanese = isJapanese;
        _isDarkTheme = InstallerEngine.ReadPreferredDarkTheme();
        _hasPayload = InstallerEngine.HasEmbeddedPayload();
        _estimatedRequiredBytes = InstallerEngine.GetEstimatedRequiredBytes();

        // Explicit DPI-aware metrics via DeviceDpi (prevents 96-DPI pixel clipping on 150%/200%+ displays)
        AutoScaleMode = AutoScaleMode.None;
        Font = new Font("Meiryo UI", 9.5f);
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = false;
        MinimizeBox = true;
        StartPosition = FormStartPosition.CenterScreen;

        _titleFont = new Font(Font.FontFamily, 14f, FontStyle.Bold);
        _sectionFont = new Font(Font.FontFamily, 10f, FontStyle.Bold);
        _boldFont = new Font(Font, FontStyle.Bold);
        _smallFont = new Font(Font.FontFamily, 8.5f);
        _monoFont = new Font("Consolas", 9.2f);

        _windowIcon = SetupVisuals.CreateWindowIcon(_uninstallMode);
        Icon = _windowIcon;

        _txtInstallDir.Text = InstallerEngine.ResolveExistingInstallDir();
        if (string.IsNullOrWhiteSpace(_txtInstallDir.Text))
            _txtInstallDir.Text = InstallerEngine.DefaultInstallDir;

        if (!_uninstallMode)
        {
            _chkStartup.Checked = InstallerEngine.IsStartupRegistered();
        }

        BuildUi();
        ApplyDpiMetrics();
        BindEvents();
        ApplyTheme();
        ApplyLocalization();
        SwitchStage(SetupStage.Configure);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        SetupVisuals.ApplyDarkTitleBar(Handle, _isDarkTheme);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (!_hasInitialSized)
        {
            _hasInitialSized = true;
            ApplyDpiMetrics();
            FitWindowToContent(centerOnScreen: true);
        }
    }

    private void BuildUi()
    {
        SuspendLayout();

        // 1. Header Banner
        _headerPanel.Paint += (_, e) =>
        {
            if (_headerPanel.Width <= 0 || _headerPanel.Height <= 0) return;
            var g = e.Graphics;
            using var brush = new LinearGradientBrush(
                _headerPanel.ClientRectangle,
                Theme.BgHeaderStart,
                Theme.BgHeaderEnd,
                0f);
            g.FillRectangle(brush, _headerPanel.ClientRectangle);
            using var pen = new Pen(Theme.BorderSubtle, Math.Max(1f, (float)DpiScale * 0.75f));
            g.DrawLine(pen, 0, _headerPanel.Height - 1, _headerPanel.Width, _headerPanel.Height - 1);
        };

        _headerGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 3,
            RowCount = 2,
            Margin = Padding.Empty
        };
        _headerGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _headerGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _headerGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _headerGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _headerGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var titleFlow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            BackColor = Color.Transparent,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        _lblTitle.Font = _titleFont;
        _lblVersionBadge.Font = _smallFont;
        _lblModeBadge.Font = _smallFont;
        titleFlow.Controls.Add(_lblTitle);
        titleFlow.Controls.Add(_lblVersionBadge);
        titleFlow.Controls.Add(_lblModeBadge);

        _lblSubtitle.Font = _smallFont;

        var rightControls = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Color.Transparent,
            Anchor = AnchorStyles.Top | AnchorStyles.Right,
            Padding = Padding.Empty
        };
        _btnLang.TextImageRelation = TextImageRelation.ImageBeforeText;
        _btnLang.ImageAlign = ContentAlignment.MiddleLeft;
        rightControls.Controls.Add(_btnThemeLight);
        rightControls.Controls.Add(_btnThemeDark);
        rightControls.Controls.Add(_btnLang);

        _headerGrid.Controls.Add(_picEmblem, 0, 0);
        _headerGrid.SetRowSpan(_picEmblem, 2);
        _headerGrid.Controls.Add(titleFlow, 1, 0);
        _headerGrid.Controls.Add(_lblSubtitle, 1, 1);
        _headerGrid.Controls.Add(rightControls, 2, 0);
        _headerGrid.SetRowSpan(rightControls, 2);
        _headerPanel.Controls.Add(_headerGrid);

        // 2. Pages
        BuildConfigureInstallPage();
        BuildConfigureUninstallPage();
        BuildRunningPage();
        BuildCompletedPage();

        _contentHost.Controls.Add(_pageConfigureInstall);
        _contentHost.Controls.Add(_pageConfigureUninstall);
        _contentHost.Controls.Add(_pageRunning);
        _contentHost.Controls.Add(_pageCompleted);

        // 3. Footer
        _footerPanel.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.BorderSubtle, Math.Max(1f, (float)DpiScale * 0.75f));
            e.Graphics.DrawLine(pen, 0, 0, _footerPanel.Width, 0);
        };

        _footerGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = false,
            BackColor = Color.Transparent,
            ColumnCount = 2,
            RowCount = 1,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        _footerGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _footerGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _footerGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        _lblFooterHint.Font = _smallFont;
        _lblFooterHint.Anchor = AnchorStyles.Left;

        _footerButtons = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            BackColor = Color.Transparent,
            Anchor = AnchorStyles.Right,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        _footerButtons.Controls.Add(_btnPrimary);
        _footerButtons.Controls.Add(_btnSecondary);

        _footerGrid.Controls.Add(_lblFooterHint, 0, 0);
        _footerGrid.Controls.Add(_footerButtons, 1, 0);
        _footerPanel.Controls.Add(_footerGrid);

        // Root docking order
        Controls.Add(_contentHost);
        Controls.Add(_stepBar);
        Controls.Add(_headerPanel);
        Controls.Add(_footerPanel);

        AcceptButton = _btnPrimary;
        CancelButton = _btnSecondary;
        ResumeLayout(performLayout: true);
    }

    private void BuildConfigureInstallPage()
    {
        _pageConfigureInstall.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _pageConfigureInstall.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _pageConfigureInstall.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _pageConfigureInstall.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        // Card 1: Installation Folder
        var dirCardGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 1,
            RowCount = 3,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        dirCardGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        dirCardGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        dirCardGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        dirCardGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _lblDirCaption.Font = _sectionFont;

        var dirInputRow = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 3,
            RowCount = 1,
            Padding = Padding.Empty
        };
        dirInputRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        dirInputRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        dirInputRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        dirInputRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _txtInstallDir.Font = _monoFont;
        _txtInstallDir.Anchor = AnchorStyles.Left | AnchorStyles.Right;

        dirInputRow.Controls.Add(_txtInstallDir, 0, 0);
        dirInputRow.Controls.Add(_btnBrowse, 1, 0);
        dirInputRow.Controls.Add(_btnResetDir, 2, 0);

        _lblDirStatus.Font = _smallFont;

        dirCardGrid.Controls.Add(_lblDirCaption, 0, 0);
        dirCardGrid.Controls.Add(dirInputRow, 0, 1);
        dirCardGrid.Controls.Add(_lblDirStatus, 0, 2);
        _cardDir.Controls.Add(dirCardGrid);

        // Card 2: Setup Options
        var optCardGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 1,
            RowCount = 5,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        optCardGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int r = 0; r < 5; r++) optCardGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _lblOptionsCaption.Font = _sectionFont;

        optCardGrid.Controls.Add(_lblOptionsCaption, 0, 0);
        optCardGrid.Controls.Add(CreateOptionRow(_chkDesktop, _lblDesktopHint), 0, 1);
        optCardGrid.Controls.Add(CreateOptionRow(_chkStartMenu, _lblStartMenuHint), 0, 2);
        optCardGrid.Controls.Add(CreateOptionRow(_chkStartup, _lblStartupHint), 0, 3);
        optCardGrid.Controls.Add(CreateOptionRow(_chkLaunchAfter, _lblLaunchHint), 0, 4);
        _cardOptions.Controls.Add(optCardGrid);

        _lblPortableNote.Font = _smallFont;

        _pageConfigureInstall.Controls.Add(_cardDir, 0, 0);
        _pageConfigureInstall.Controls.Add(_cardOptions, 0, 1);
        _pageConfigureInstall.Controls.Add(_lblPortableNote, 0, 2);
    }

    private TableLayoutPanel CreateOptionRow(CheckBox chk, Label hint)
    {
        var row = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 2,
            Cursor = Cursors.Hand
        };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        row.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        chk.Font = _boldFont;
        chk.Cursor = Cursors.Hand;

        hint.Font = _smallFont;
        hint.Cursor = Cursors.Hand;

        void ToggleCheck()
        {
            if (!_isBusy && chk.Enabled) chk.Checked = !chk.Checked;
        }
        row.Click += (_, _) => ToggleCheck();
        hint.Click += (_, _) => ToggleCheck();

        void EnterHover(object? s, EventArgs e) => row.BackColor = Theme.RowHover;
        void LeaveHover(object? s, EventArgs e) => row.BackColor = Theme.BgCard;
        row.MouseEnter += EnterHover;
        row.MouseLeave += LeaveHover;
        chk.MouseEnter += EnterHover;
        chk.MouseLeave += LeaveHover;
        hint.MouseEnter += EnterHover;
        hint.MouseLeave += LeaveHover;

        row.Controls.Add(chk, 0, 0);
        row.Controls.Add(hint, 0, 1);
        _optionRows.Add(row);
        _optionHintLabels.Add(hint);
        return row;
    }

    private void BuildConfigureUninstallPage()
    {
        _pageConfigureUninstall.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _pageConfigureUninstall.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _pageConfigureUninstall.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var targetGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 1,
            RowCount = 3,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        targetGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int r = 0; r < 3; r++) targetGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _lblUninstallCaption.Font = _sectionFont;
        _lblUninstallDir.Font = _monoFont;
        _pnlUninstallDirBox.Controls.Add(_lblUninstallDir);
        _pnlUninstallDirBox.Margin = Padding.Empty;

        targetGrid.Controls.Add(_lblUninstallCaption, 0, 0);
        targetGrid.Controls.Add(_lblUninstallDesc, 0, 1);
        targetGrid.Controls.Add(_pnlUninstallDirBox, 0, 2);
        _cardUninstallTarget.Controls.Add(targetGrid);

        var dataGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 1,
            RowCount = 4,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        dataGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int r = 0; r < 4; r++) dataGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _lblUninstallDataCaption.Font = _sectionFont;
        _chkRemoveUserData.Font = _boldFont;
        _chkRemoveUserData.Cursor = Cursors.Hand;
        _lblRemoveUserDataHint.Font = _smallFont;
        _lblUninstallSafeNote.Font = _smallFont;

        dataGrid.Controls.Add(_lblUninstallDataCaption, 0, 0);
        dataGrid.Controls.Add(_chkRemoveUserData, 0, 1);
        dataGrid.Controls.Add(_lblRemoveUserDataHint, 0, 2);
        dataGrid.Controls.Add(_lblUninstallSafeNote, 0, 3);
        _cardUninstallData.Controls.Add(dataGrid);

        _pageConfigureUninstall.Controls.Add(_cardUninstallTarget, 0, 0);
        _pageConfigureUninstall.Controls.Add(_cardUninstallData, 0, 1);
    }

    private void BuildRunningPage()
    {
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.Transparent,
            ColumnCount = 1,
            RowCount = 4,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var topRow = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 2,
            RowCount = 1,
            Padding = Padding.Empty
        };
        topRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        topRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        topRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _lblProgressHeading.Font = _sectionFont;
        _lblProgressPercent.Font = _sectionFont;
        _lblProgressPercent.Anchor = AnchorStyles.Right;
        topRow.Controls.Add(_lblProgressHeading, 0, 0);
        topRow.Controls.Add(_lblProgressPercent, 1, 0);

        _lblProgressDetail.Font = _smallFont;
        _txtLog.Font = _monoFont;
        _txtLog.Margin = Padding.Empty;

        grid.Controls.Add(topRow, 0, 0);
        grid.Controls.Add(_progressBar, 0, 1);
        grid.Controls.Add(_lblProgressDetail, 0, 2);
        grid.Controls.Add(_txtLog, 0, 3);

        _cardProgress.Controls.Add(grid);
        _pageRunning.Controls.Add(_cardProgress);
    }

    private void BuildCompletedPage()
    {
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.Transparent,
            ColumnCount = 1,
            RowCount = 6,
            Margin = Padding.Empty
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int r = 0; r < 5; r++) grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var heroRow = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 2,
            RowCount = 2,
            Padding = Padding.Empty
        };
        heroRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        heroRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        heroRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        heroRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _lblCompleteTitle.Font = _titleFont;

        heroRow.Controls.Add(_picComplete, 0, 0);
        heroRow.SetRowSpan(_picComplete, 2);
        heroRow.Controls.Add(_lblCompleteTitle, 1, 0);
        heroRow.Controls.Add(_lblCompleteBody, 1, 1);

        _lblCompletePathCaption.Font = _boldFont;
        _lblCompletePath.Font = _monoFont;
        _pnlCompletePathBox.Controls.Add(_lblCompletePath);

        _chkFinishLaunch.Font = _boldFont;
        _chkFinishLaunch.Cursor = Cursors.Hand;

        grid.Controls.Add(heroRow, 0, 0);
        grid.Controls.Add(_lblCompletePathCaption, 0, 1);
        grid.Controls.Add(_pnlCompletePathBox, 0, 2);
        grid.Controls.Add(_btnOpenFolder, 0, 3);
        grid.Controls.Add(_chkFinishLaunch, 0, 4);

        _cardCompleted.Controls.Add(grid);
        _pageCompleted.Controls.Add(_cardCompleted);
    }

    /// <summary>
    /// 現在のモニター DPI（100%〜250%+）に合わせて全サイズ・余白・最小幅・角丸半径を再計算する。
    /// </summary>
    private void ApplyDpiMetrics()
    {
        SuspendLayout();

        // Header metrics
        _headerGrid.Padding = SPad(20, 14, 18, 14);
        _picEmblem.Size = new Size(S(48), S(48));
        _picEmblem.Margin = SPad(0, 2, 14, 2);
        _lblTitle.Margin = SPad(0, 0, 10, 0);
        _lblVersionBadge.Padding = SPad(9, 2, 9, 2);
        _lblVersionBadge.Margin = SPad(0, 4, 6, 0);
        _lblModeBadge.Padding = SPad(10, 2, 10, 2);
        _lblModeBadge.Margin = SPad(0, 4, 0, 0);
        _lblSubtitle.Margin = SPad(2, 4, 8, 0);

        _btnThemeLight.Size = new Size(S(34), S(30));
        _btnThemeLight.Margin = SPad(0, 0, 4, 0);
        _btnThemeDark.Size = new Size(S(34), S(30));
        _btnThemeDark.Margin = SPad(0, 0, 8, 0);
        _btnLang.Padding = SPad(9, 3, 9, 3);
        _btnLang.MinimumSize = new Size(0, S(30));
        _btnLang.Margin = Padding.Empty;

        // Step bar & containers
        _stepBar.Height = S(44);
        _contentHost.Padding = SPad(20, 14, 20, 10);
        _footerPanel.Padding = SPad(20, 12, 20, 12);

        // Footer buttons (AutoSize + DPI-scaled padding/min height)
        _lblFooterHint.Margin = SPad(0, 0, 12, 0);
        _btnPrimary.Padding = SPad(18, 6, 18, 6);
        _btnPrimary.MinimumSize = new Size(S(148), S(36));
        _btnPrimary.Margin = SPad(10, 0, 0, 0);
        _btnSecondary.Padding = SPad(14, 6, 14, 6);
        _btnSecondary.MinimumSize = new Size(S(100), S(36));
        _btnSecondary.Margin = Padding.Empty;

        // Cards
        foreach (var card in new[] { _cardDir, _cardOptions, _cardUninstallTarget, _cardUninstallData, _cardProgress, _cardCompleted })
        {
            card.Padding = SPad(18, 14, 18, 14);
            card.CornerRadius = S(10);
        }
        _cardDir.Margin = SPad(0, 0, 0, 12);
        _cardOptions.Margin = SPad(0, 0, 0, 8);
        _cardUninstallTarget.Margin = SPad(0, 0, 0, 12);
        _cardUninstallData.Margin = Padding.Empty;

        // Install configure controls
        _lblDirCaption.Margin = SPad(0, 0, 0, 8);
        _txtInstallDir.Margin = SPad(0, 3, 8, 3);
        _btnBrowse.Padding = SPad(10, 4, 10, 4);
        _btnBrowse.MinimumSize = new Size(0, S(30));
        _btnBrowse.Margin = SPad(0, 0, 6, 0);
        _btnResetDir.Padding = SPad(10, 4, 10, 4);
        _btnResetDir.MinimumSize = new Size(0, S(30));
        _btnResetDir.Margin = Padding.Empty;
        _lblDirStatus.Margin = SPad(0, 6, 0, 0);

        _lblOptionsCaption.Margin = SPad(0, 0, 0, 6);
        foreach (var row in _optionRows)
        {
            row.Padding = SPad(8, 5, 8, 5);
            row.Margin = SPad(0, 1, 0, 1);
        }
        foreach (var hint in _optionHintLabels)
        {
            hint.Margin = SPad(22, 1, 0, 0);
        }
        _lblPortableNote.Margin = SPad(4, 2, 4, 0);

        // Uninstall configure controls
        _lblUninstallCaption.Margin = SPad(0, 0, 0, 6);
        _lblUninstallDesc.Margin = SPad(0, 0, 0, 8);
        _pnlUninstallDirBox.Padding = SPad(10, 8, 10, 8);
        _lblUninstallDataCaption.Margin = SPad(0, 0, 0, 8);
        _chkRemoveUserData.Margin = SPad(2, 0, 0, 3);
        _lblRemoveUserDataHint.Margin = SPad(22, 0, 0, 12);
        _lblUninstallSafeNote.Margin = SPad(2, 0, 0, 0);

        // Running controls
        _progressBar.Height = S(14);
        _progressBar.Margin = SPad(0, 8, 0, 10);
        _lblProgressDetail.Margin = SPad(0, 0, 0, 10);

        // Completed controls
        _picComplete.Size = new Size(S(56), S(56));
        _picComplete.Margin = SPad(0, 0, 16, 0);
        _lblCompleteTitle.Margin = SPad(0, 2, 0, 6);
        _lblCompletePathCaption.Margin = SPad(0, 16, 0, 6);
        _pnlCompletePathBox.Padding = SPad(10, 8, 10, 8);
        _pnlCompletePathBox.Margin = SPad(0, 0, 0, 14);
        _btnOpenFolder.Padding = SPad(12, 5, 12, 5);
        _btnOpenFolder.MinimumSize = new Size(0, S(34));
        _btnOpenFolder.Margin = SPad(0, 0, 0, 14);
        _chkFinishLaunch.Margin = SPad(2, 0, 0, 0);

        // v2.6.32 (P2-06): 作業領域を絶対上限として最小・最大サイズを算出し、高 DPI・小画面でもはみ出しを禁止する
        var wa = (Screen.FromControl(this) ?? Screen.PrimaryScreen)?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        int ncW = IsHandleCreated ? Math.Max(0, Width - ClientSize.Width) : 16;
        int ncH = IsHandleCreated ? Math.Max(0, Height - ClientSize.Height) : 39;
        var initBounds = ComputeClampedInstallerBounds(S(740), S(620), S(560), S(420), wa.Width, wa.Height, ncW, ncH);
        MaximumSize = new Size(initBounds.MaxOuterWidth, initBounds.MaxOuterHeight);
        MinimumSize = new Size(initBounds.MinOuterWidth, initBounds.MinOuterHeight);
        int clampedCurW = Math.Clamp(ClientSize.Width, Math.Max(220, initBounds.MinOuterWidth - ncW), Math.Max(220, initBounds.MaxOuterWidth - ncW));
        int clampedCurH = Math.Clamp(ClientSize.Height, Math.Max(180, initBounds.MinOuterHeight - ncH), Math.Max(180, initBounds.MaxOuterHeight - ncH));
        if (ClientSize.Width != clampedCurW || ClientSize.Height != clampedCurH)
        {
            ClientSize = new Size(clampedCurW, clampedCurH);
        }

        UpdateWrapWidths();
        ResumeLayout(performLayout: true);
    }

    internal static (int ClientWidth, int ClientHeight, int MinOuterWidth, int MinOuterHeight, int MaxOuterWidth, int MaxOuterHeight)
        ComputeClampedInstallerBounds(
            int desiredClientW,
            int desiredClientH,
            int desiredMinClientW,
            int desiredMinClientH,
            int workAreaWidth,
            int workAreaHeight,
            int nonClientWidth,
            int nonClientHeight)
    {
        int safeWaW = Math.Max(320, workAreaWidth);
        int safeWaH = Math.Max(240, workAreaHeight);
        int ncW = Math.Max(0, nonClientWidth);
        int ncH = Math.Max(0, nonClientHeight);

        int maxOuterW = Math.Max(260, safeWaW - 24);
        int maxOuterH = Math.Max(200, safeWaH - 24);
        maxOuterW = Math.Min(maxOuterW, safeWaW);
        maxOuterH = Math.Min(maxOuterH, safeWaH);

        int maxClientW = Math.Max(200, maxOuterW - ncW);
        int maxClientH = Math.Max(140, maxOuterH - ncH);

        int clientW = Math.Clamp(desiredClientW, Math.Min(260, maxClientW), maxClientW);
        int clientH = Math.Clamp(desiredClientH, Math.Min(200, maxClientH), maxClientH);

        int minOuterW = Math.Clamp(desiredMinClientW + ncW, Math.Min(260, maxOuterW), Math.Min(clientW + ncW, maxOuterW));
        int minOuterH = Math.Clamp(desiredMinClientH + ncH, Math.Min(200, maxOuterH), Math.Min(clientH + ncH, maxOuterH));

        return (clientW, clientH, minOuterW, minOuterH, maxOuterW, maxOuterH);
    }

    /// <summary>
    /// 現在のウィンドウ幅に合わせて全折り返しラベルの MaximumSize を動的に更新する。
    /// </summary>
    private void UpdateWrapWidths()
    {
        int cw = Math.Max(240, ClientSize.Width);
        int headerSubW = Math.Max(160, cw - S(240));
        int cardInnerW = Math.Max(180, cw - S(84));
        int indentedW = Math.Max(160, cardInnerW - S(28));
        int completeBodyW = Math.Max(160, cardInnerW - S(84));
        int footerHintW = Math.Max(140, cw - S(280));

        _lblSubtitle.MaximumSize = new Size(headerSubW, 0);
        _lblDirStatus.MaximumSize = new Size(cardInnerW, 0);
        foreach (var hint in _optionHintLabels)
        {
            hint.MaximumSize = new Size(indentedW, 0);
        }
        _lblPortableNote.MaximumSize = new Size(Math.Max(180, cw - S(52)), 0);

        _lblUninstallDesc.MaximumSize = new Size(cardInnerW, 0);
        _lblUninstallDir.MaximumSize = new Size(Math.Max(160, cardInnerW - S(24)), 0);
        _lblRemoveUserDataHint.MaximumSize = new Size(indentedW, 0);
        _lblUninstallSafeNote.MaximumSize = new Size(cardInnerW, 0);

        _lblProgressDetail.MaximumSize = new Size(cardInnerW, 0);
        _lblCompleteBody.MaximumSize = new Size(completeBodyW, 0);
        _lblCompletePath.MaximumSize = new Size(Math.Max(160, cardInnerW - S(24)), 0);

        // v2.7.39: ヘッダー高さを実計測から明示設定し、高 DPI や狭幅でのサブタイトル折り返し見切れを防止する。
        if (_headerGrid != null)
        {
            int headerPrefH = _headerGrid.GetPreferredSize(new Size(cw, 0)).Height;
            int minHeaderH = Math.Max(S(78), _picEmblem.Height + _picEmblem.Margin.Vertical + _headerGrid.Padding.Vertical);
            int targetHeaderH = Math.Max(minHeaderH, headerPrefH + S(4));
            if (_headerPanel.Height != targetHeaderH)
            {
                _headerPanel.Height = targetHeaderH;
            }
        }

        // v2.6.35 (P2-03) / v2.7.39:
        // ・横並び時は _footerButtons.WrapContents = false を強制し、TableLayoutPanel の AutoSize 列計測で
        //   「キャンセル」ボタンが「インストール開始」の下へ誤折り返しされてヒント文が下端で見切れる不具合を根絶する。
        // ・_footerPanel の高さを AutoSize 任せにせず、実測したボタン高さ・ヒント高さ・上下余白から明示設定する。
        if (_footerGrid != null && _footerButtons != null)
        {
            int footerAvailW = Math.Max(120, cw - _footerPanel.Padding.Horizontal);
            int maxSingleBtnW = Math.Max(80, footerAvailW - S(8));
            int btnMinH = S(36);
            _btnPrimary.MinimumSize = new Size(Math.Min(S(148), maxSingleBtnW), btnMinH);
            _btnPrimary.MaximumSize = new Size(maxSingleBtnW, 0);
            _btnSecondary.MinimumSize = new Size(Math.Min(S(100), maxSingleBtnW), btnMinH);
            _btnSecondary.MaximumSize = new Size(maxSingleBtnW, 0);

            var prefPrimary = _btnPrimary.GetPreferredSize(Size.Empty);
            int primaryW = Math.Clamp(Math.Max(_btnPrimary.MinimumSize.Width, prefPrimary.Width), 1, maxSingleBtnW);
            int primaryH = Math.Max(btnMinH, prefPrimary.Height);

            bool hasSecondary = _stage != SetupStage.Completed;
            int secondaryW = 0;
            int secondaryH = 0;
            if (hasSecondary)
            {
                var prefSecondary = _btnSecondary.GetPreferredSize(Size.Empty);
                secondaryW = Math.Clamp(Math.Max(_btnSecondary.MinimumSize.Width, prefSecondary.Width), 1, maxSingleBtnW);
                secondaryH = Math.Max(btnMinH, prefSecondary.Height);
            }

            int btnGap = hasSecondary ? S(10) : 0;
            int buttonsSingleRowW = primaryW + btnGap + secondaryW;
            int buttonsSingleRowH = Math.Max(primaryH, secondaryH);
            int hintGap = S(12);
            int minHintSideBySideW = S(180);

            bool stackVertically = footerAvailW < (buttonsSingleRowW + hintGap + minHintSideBySideW);
            int targetFooterH;
            if (stackVertically)
            {
                bool wrapButtons = hasSecondary && (buttonsSingleRowW > footerAvailW);
                _footerButtons.WrapContents = wrapButtons;
                _btnPrimary.Margin = wrapButtons ? Padding.Empty : (hasSecondary ? SPad(10, 0, 0, 0) : Padding.Empty);
                _btnSecondary.Margin = wrapButtons ? SPad(0, 6, 0, 0) : Padding.Empty;

                if (_footerGrid.ColumnCount != 1 || _footerGrid.RowCount != 2)
                {
                    _footerGrid.SuspendLayout();
                    _footerGrid.Controls.Clear();
                    _footerGrid.ColumnStyles.Clear();
                    _footerGrid.RowStyles.Clear();
                    _footerGrid.ColumnCount = 1;
                    _footerGrid.RowCount = 2;
                    _footerGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                    _footerGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                    _footerGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                    _footerButtons.Dock = DockStyle.Fill;
                    _footerGrid.Controls.Add(_lblFooterHint, 0, 0);
                    _footerGrid.Controls.Add(_footerButtons, 0, 1);
                    _footerGrid.ResumeLayout(performLayout: true);
                }

                _lblFooterHint.Anchor = AnchorStyles.Left;
                _lblFooterHint.Margin = SPad(0, 0, 0, 8);
                _lblFooterHint.MaximumSize = new Size(footerAvailW, 0);
                _footerButtons.MaximumSize = new Size(footerAvailW, 0);

                int hintH = _lblFooterHint.GetPreferredSize(new Size(footerAvailW, 0)).Height;
                int btnsH = wrapButtons ? (primaryH + secondaryH + S(8)) : buttonsSingleRowH;
                int gridPrefH = _footerGrid.GetPreferredSize(new Size(footerAvailW, 0)).Height;
                int contentH = Math.Max(gridPrefH, hintH + _lblFooterHint.Margin.Vertical + btnsH);
                targetFooterH = contentH + _footerPanel.Padding.Vertical + S(6);
            }
            else
            {
                _footerButtons.WrapContents = false;
                _btnPrimary.Margin = hasSecondary ? SPad(10, 0, 0, 0) : Padding.Empty;
                _btnSecondary.Margin = Padding.Empty;

                if (_footerGrid.ColumnCount != 2 || _footerGrid.RowCount != 1)
                {
                    _footerGrid.SuspendLayout();
                    _footerGrid.Controls.Clear();
                    _footerGrid.ColumnStyles.Clear();
                    _footerGrid.RowStyles.Clear();
                    _footerGrid.ColumnCount = 2;
                    _footerGrid.RowCount = 1;
                    _footerGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                    _footerGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                    _footerGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                    _footerButtons.Dock = DockStyle.None;
                    _footerButtons.Anchor = AnchorStyles.Right;
                    _footerGrid.Controls.Add(_lblFooterHint, 0, 0);
                    _footerGrid.Controls.Add(_footerButtons, 1, 0);
                    _footerGrid.ResumeLayout(performLayout: true);
                }

                int actualHintAvailW = Math.Max(120, footerAvailW - buttonsSingleRowW - hintGap - S(4));
                _lblFooterHint.Anchor = AnchorStyles.Left;
                _lblFooterHint.Margin = SPad(0, 0, 12, 0);
                _lblFooterHint.MaximumSize = new Size(actualHintAvailW, 0);
                _footerButtons.MaximumSize = Size.Empty;

                int hintH = _lblFooterHint.GetPreferredSize(new Size(actualHintAvailW, 0)).Height;
                int rowH = Math.Max(hintH, buttonsSingleRowH);
                targetFooterH = rowH + _footerPanel.Padding.Vertical + S(4);
            }

            _footerPanel.MinimumSize = new Size(0, targetFooterH);
            if (_footerPanel.Height != targetFooterH)
            {
                _footerPanel.Height = targetFooterH;
            }
            _footerButtons.PerformLayout();
            _footerGrid.PerformLayout();
            _footerPanel.PerformLayout();
        }
        else
        {
            _lblFooterHint.MaximumSize = new Size(footerHintW, 0);
        }
    }

    /// <summary>
    /// v2.6.32 (P2-06): 現在のモニター作業領域を絶対上限として、拡大・縮小の双方向で最適なサイズへ調整し、
    /// 収まらない本文は _contentHost.AutoScroll でスクロールさせつつ操作ボタンを常時表示する。
    /// </summary>
    private void FitWindowToContent(bool centerOnScreen = false)
    {
        if (_isFittingBounds) return;
        _isFittingBounds = true;
        try
        {
        var wa = (Screen.FromControl(this) ?? Screen.PrimaryScreen)?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        _lastMonitorSig = (wa.Left, wa.Top, wa.Width, wa.Height, DeviceDpi);
        int ncW = IsHandleCreated ? Math.Max(0, Width - ClientSize.Width) : 16;
        int ncH = IsHandleCreated ? Math.Max(0, Height - ClientSize.Height) : 39;

        var preBounds = ComputeClampedInstallerBounds(S(740), S(620), S(560), S(420), wa.Width, wa.Height, ncW, ncH);
        MaximumSize = new Size(preBounds.MaxOuterWidth, preBounds.MaxOuterHeight);
        MinimumSize = new Size(preBounds.MinOuterWidth, preBounds.MinOuterHeight);

        int targetW = preBounds.ClientWidth;
        if (ClientSize.Width != targetW)
        {
            ClientSize = new Size(targetW, Math.Min(ClientSize.Height, preBounds.MaxOuterHeight - ncH));
        }

        UpdateWrapWidths();
        PerformLayout();

        int contentNeededH;
        if (_stage == SetupStage.Configure)
        {
            Control activePage = _uninstallMode ? _pageConfigureUninstall : _pageConfigureInstall;
            var pref = activePage.GetPreferredSize(new Size(Math.Max(220, ClientSize.Width - _contentHost.Padding.Horizontal), 0));
            contentNeededH = pref.Height + _contentHost.Padding.Vertical + S(12);
        }
        else
        {
            contentNeededH = S(390);
        }

        int chromeH = _headerPanel.Height + _stepBar.Height + _footerPanel.Height;
        int desiredClientH = Math.Max(S(500), chromeH + contentNeededH);

        var finalBounds = ComputeClampedInstallerBounds(targetW, desiredClientH, S(560), S(420), wa.Width, wa.Height, ncW, ncH);
        MaximumSize = new Size(finalBounds.MaxOuterWidth, finalBounds.MaxOuterHeight);
        MinimumSize = new Size(finalBounds.MinOuterWidth, finalBounds.MinOuterHeight);

        if (ClientSize.Width != finalBounds.ClientWidth || ClientSize.Height != finalBounds.ClientHeight)
        {
            ClientSize = new Size(finalBounds.ClientWidth, finalBounds.ClientHeight);
            UpdateWrapWidths();
            PerformLayout();
        }

        if (centerOnScreen || Right > wa.Right || Bottom > wa.Bottom || Left < wa.Left || Top < wa.Top)
        {
            int x = wa.Left + Math.Max(0, (wa.Width - Width) / 2);
            int y = wa.Top + Math.Max(0, (wa.Height - Height) / 2);
            Location = new Point(x, y);
        }
        }
        finally
        {
            _isFittingBounds = false;
        }
    }

    private void ReclampIfMonitorChanged(bool force)
    {
        if (IsDisposed || _isFittingBounds) return;
        var wa = (Screen.FromControl(this) ?? Screen.PrimaryScreen)?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        var curSig = (wa.Left, wa.Top, wa.Width, wa.Height, DeviceDpi);
        if (!force && _lastMonitorSig.HasValue && _lastMonitorSig.Value == curSig) return;
        ApplyDpiMetrics();
        FitWindowToContent(centerOnScreen: false);
    }

    private void BindEvents()
    {
        Resize += (_, _) => UpdateWrapWidths();
        LocationChanged += (_, _) => ReclampIfMonitorChanged(force: false);

        DpiChanged += (_, _) =>
        {
            ApplyDpiMetrics();
            ApplyTheme();
            FitWindowToContent(centerOnScreen: false);
        };

        void OnDisplaySettingsChanged(object? s, EventArgs e)
        {
            if (IsDisposed) return;
            try
            {
                if (IsHandleCreated && InvokeRequired)
                    BeginInvoke((Action)(() => ReclampIfMonitorChanged(force: true)));
                else
                    ReclampIfMonitorChanged(force: true);
            }
            catch { }
        }
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        FormClosed += (_, _) => SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;

        _btnThemeLight.Click += (_, _) => { _isDarkTheme = false; ApplyTheme(); };
        _btnThemeDark.Click += (_, _) => { _isDarkTheme = true; ApplyTheme(); };
        _btnLang.Click += (_, _) =>
        {
            _isJapanese = !_isJapanese;
            ApplyLocalization();
            FitWindowToContent(centerOnScreen: false);
        };

        _txtInstallDir.TextChanged += (_, _) => RefreshDirectoryStatus();
        _btnResetDir.Click += (_, _) => _txtInstallDir.Text = InstallerEngine.DefaultInstallDir;

        _btnBrowse.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog
            {
                SelectedPath = Directory.Exists(_txtInstallDir.Text) ? _txtInstallDir.Text : InstallerEngine.DefaultInstallDir,
                Description = _isJapanese ? "FTPDX のインストール先フォルダを選択してください" : "Select installation folder for FTPDX"
            };
            if (dlg.ShowDialog(this) == DialogResult.OK)
            {
                _txtInstallDir.Text = InstallerEngine.NormalizeChosenInstallDir(dlg.SelectedPath);
            }
        };

        _btnOpenFolder.Click += (_, _) =>
        {
            if (Directory.Exists(_completedInstallDir))
            {
                try
                {
                    string explorer = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                        "explorer.exe");
                    var psi = new ProcessStartInfo(File.Exists(explorer) ? explorer : "explorer.exe")
                    {
                        UseShellExecute = false
                    };
                    psi.ArgumentList.Add(_completedInstallDir);
                    Process.Start(psi);
                }
                catch { }
            }
        };

        _btnSecondary.Click += (_, _) => Close();
        _btnPrimary.Click += async (_, _) =>
        {
            if (_stage == SetupStage.Completed)
            {
                _launchOnFinish = !_uninstallMode && _chkFinishLaunch.Checked;
                Close();
                return;
            }
            if (_uninstallMode) await RunUninstallAsync();
            else await RunInstallAsync();
        };

        FormClosing += (_, e) =>
        {
            if (_isBusy) e.Cancel = true;
        };

        FormClosed += (_, _) =>
        {
            if (!_uninstallMode && _launchOnFinish && !string.IsNullOrWhiteSpace(_completedInstallDir))
            {
                string exePath = Path.Combine(_completedInstallDir, "FTPDX.exe");
                if (File.Exists(exePath))
                {
                    try
                    {
                        var launchPsi = InstallerEngine.BuildPostInstallLaunchStartInfo(
                            exePath,
                            _completedInstallDir,
                            Environment.IsPrivilegedProcess);
                        Process.Start(launchPsi);
                    }
                    catch
                    {
                        try
                        {
                            Process.Start(new ProcessStartInfo(exePath)
                            {
                                WorkingDirectory = _completedInstallDir,
                                UseShellExecute = true
                            });
                        }
                        catch { }
                    }
                }
            }

            // 完了画面を閉じた直後（プロセス終了直前）にアンインストーラー自身と空フォルダの遅延削除を開始
            if (_uninstallMode && _uninstallOutcome is { NeedsDeferredSelfCleanup: true } outcome)
            {
                InstallerEngine.ScheduleSelfCleanupAfterExit(outcome.UninstallerExePath, outcome.InstallDirectory);
            }

            _toolTip.Dispose();
            _titleFont?.Dispose();
            _sectionFont?.Dispose();
            _boldFont?.Dispose();
            _smallFont?.Dispose();
            _monoFont?.Dispose();
            _emblemBitmap?.Dispose();
            _completeBitmap?.Dispose();
            _sunBitmap?.Dispose();
            _moonBitmap?.Dispose();
            _globeBitmap?.Dispose();
            _windowIcon?.Dispose();
        };
    }

    private void SwitchStage(SetupStage stage)
    {
        _stage = stage;
        _stepBar.ActiveStep = stage switch
        {
            SetupStage.Configure => 0,
            SetupStage.Running => 1,
            _ => 2
        };
        _stepBar.Invalidate();

        _pageConfigureInstall.Visible = stage == SetupStage.Configure && !_uninstallMode;
        _pageConfigureUninstall.Visible = stage == SetupStage.Configure && _uninstallMode;
        _pageRunning.Visible = stage == SetupStage.Running;
        _pageCompleted.Visible = stage == SetupStage.Completed;

        _btnSecondary.Visible = stage != SetupStage.Completed;
        UpdateFooterAndButtons();
        UpdateWrapWidths();
        PerformLayout();
    }

    private void StyleButton(Button btn, Color? accent = null, bool isActivePill = false)
    {
        btn.FlatStyle = FlatStyle.Flat;
        btn.FlatAppearance.BorderSize = 1;
        btn.UseVisualStyleBackColor = false;
        btn.TextAlign = ContentAlignment.MiddleCenter;

        if (!btn.Enabled)
        {
            btn.Cursor = Cursors.Default;
            btn.BackColor = Theme.IsDark ? Color.FromArgb(40, 44, 54) : Color.FromArgb(224, 230, 238);
            btn.ForeColor = Theme.IsDark ? Color.FromArgb(105, 114, 130) : Color.FromArgb(142, 152, 168);
            btn.FlatAppearance.BorderColor = Theme.IsDark ? Color.FromArgb(52, 57, 70) : Color.FromArgb(204, 212, 224);
            btn.FlatAppearance.MouseOverBackColor = btn.BackColor;
            return;
        }

        btn.Cursor = Cursors.Hand;
        if (accent.HasValue)
        {
            btn.BackColor = accent.Value;
            btn.ForeColor = Color.White;
            btn.FlatAppearance.BorderColor = accent.Value;
            btn.FlatAppearance.MouseOverBackColor = ControlPaint.Light(accent.Value, 0.14f);
            if (_boldFont != null) btn.Font = _boldFont;
        }
        else if (isActivePill)
        {
            btn.BackColor = Theme.BgBadge;
            btn.ForeColor = Theme.AccentPrimary;
            btn.FlatAppearance.BorderColor = Theme.AccentPrimary;
            btn.FlatAppearance.MouseOverBackColor = Theme.ButtonHover;
        }
        else
        {
            btn.BackColor = Theme.ButtonBg;
            btn.ForeColor = Theme.TextPrimary;
            btn.FlatAppearance.BorderColor = Theme.BorderColor;
            btn.FlatAppearance.MouseOverBackColor = Theme.ButtonHover;
        }
    }

    private void ApplyTheme()
    {
        var t = Theme;
        BackColor = t.BgWindow;
        ForeColor = t.TextPrimary;
        if (IsHandleCreated)
        {
            SetupVisuals.ApplyDarkTitleBar(Handle, t.IsDark);
        }

        _headerPanel.Invalidate();
        _footerPanel.BackColor = t.BgSubPanel;
        _footerPanel.Invalidate();
        _contentHost.BackColor = t.BgWindow;
        _pageConfigureInstall.BackColor = t.BgWindow;
        _pageConfigureUninstall.BackColor = t.BgWindow;
        _pageRunning.BackColor = t.BgWindow;
        _pageCompleted.BackColor = t.BgWindow;

        _stepBar.Theme = t;
        _stepBar.AccentColor = ActiveAccent;
        _stepBar.Invalidate();

        foreach (var card in new[] { _cardDir, _cardOptions, _cardUninstallTarget, _cardUninstallData, _cardProgress, _cardCompleted })
        {
            card.CardBackColor = t.BgCard;
            card.CardBorderColor = t.BorderColor;
            card.BackColor = t.BgWindow;
            card.Invalidate();
        }

        foreach (var row in _optionRows) row.BackColor = t.BgCard;

        _lblTitle.ForeColor = t.TextPrimary;
        _lblSubtitle.ForeColor = t.TextSecondary;

        _lblVersionBadge.PillBackColor = t.BgBadge;
        _lblVersionBadge.PillForeColor = t.AccentPrimary;
        _lblVersionBadge.Invalidate();

        _lblModeBadge.PillBackColor = _uninstallMode
            ? (t.IsDark ? Color.FromArgb(72, 32, 36) : Color.FromArgb(254, 226, 226))
            : (t.IsDark ? Color.FromArgb(26, 56, 42) : Color.FromArgb(220, 252, 231));
        _lblModeBadge.PillForeColor = _uninstallMode ? t.AccentDanger : t.AccentSuccess;
        _lblModeBadge.Invalidate();

        _lblDirCaption.ForeColor = t.TextPrimary;
        _lblOptionsCaption.ForeColor = t.TextPrimary;
        _lblUninstallCaption.ForeColor = t.TextPrimary;
        _lblUninstallDataCaption.ForeColor = t.TextPrimary;
        _lblProgressHeading.ForeColor = t.TextPrimary;
        _lblProgressPercent.ForeColor = ActiveAccent;
        _lblCompleteTitle.ForeColor = t.TextPrimary;
        _lblCompletePathCaption.ForeColor = t.TextPrimary;

        _txtInstallDir.BackColor = t.BgInput;
        _txtInstallDir.ForeColor = t.TextPrimary;
        _txtLog.BackColor = t.BgSubPanel;
        _txtLog.ForeColor = t.TextSecondary;

        foreach (var chk in new[] { _chkDesktop, _chkStartMenu, _chkStartup, _chkLaunchAfter, _chkRemoveUserData, _chkFinishLaunch })
        {
            chk.ForeColor = t.TextPrimary;
        }
        foreach (var lbl in new[]
        {
            _lblDesktopHint, _lblStartMenuHint, _lblStartupHint, _lblLaunchHint,
            _lblPortableNote, _lblUninstallDesc, _lblRemoveUserDataHint, _lblUninstallSafeNote,
            _lblProgressDetail, _lblCompleteBody, _lblFooterHint
        })
        {
            lbl.ForeColor = t.TextSecondary;
        }

        _pnlUninstallDirBox.BackColor = t.BgSubPanel;
        _lblUninstallDir.ForeColor = t.TextPrimary;
        _pnlCompletePathBox.BackColor = t.BgSubPanel;
        _lblCompletePath.ForeColor = t.TextPrimary;

        _progressBar.TrackColor = t.BorderSubtle;
        _progressBar.FillStartColor = ActiveAccent;
        _progressBar.FillEndColor = ControlPaint.Light(ActiveAccent, 0.25f);
        _progressBar.Invalidate();

        // DPI-scaled crisp vector icons
        int icon16 = Math.Clamp(S(16), 16, 40);
        int emblemPx = Math.Clamp(S(48), 48, 128);
        int completePx = Math.Clamp(S(56), 56, 128);

        _emblemBitmap?.Dispose();
        _emblemBitmap = SetupVisuals.CreateBrandEmblem(_uninstallMode, emblemPx);
        _picEmblem.Image = _emblemBitmap;

        _completeBitmap?.Dispose();
        _completeBitmap = SetupVisuals.CreateCompleteIcon(t.AccentSuccess, completePx);
        _picComplete.Image = _completeBitmap;

        _sunBitmap?.Dispose();
        _sunBitmap = SetupVisuals.CreateSunIcon(t.IsDark, !t.IsDark, icon16);
        _btnThemeLight.Image = _sunBitmap;

        _moonBitmap?.Dispose();
        _moonBitmap = SetupVisuals.CreateMoonIcon(t.IsDark, t.IsDark, icon16);
        _btnThemeDark.Image = _moonBitmap;

        _globeBitmap?.Dispose();
        _globeBitmap = SetupVisuals.CreateGlobeIcon(t.IsDark, icon16);
        _btnLang.Image = _globeBitmap;

        StyleButton(_btnThemeLight, isActivePill: !t.IsDark);
        StyleButton(_btnThemeDark, isActivePill: t.IsDark);
        StyleButton(_btnLang);
        StyleButton(_btnBrowse);
        StyleButton(_btnResetDir);
        StyleButton(_btnOpenFolder);
        UpdateFooterAndButtons();
        RefreshDirectoryStatus();
    }

    private void UpdateFooterAndButtons()
    {
        if (_stage == SetupStage.Completed)
        {
            StyleButton(_btnPrimary, Theme.AccentSuccess);
            StyleButton(_btnSecondary);
            return;
        }

        StyleButton(_btnPrimary, ActiveAccent);
        StyleButton(_btnSecondary);
    }

    private void ApplyLocalization()
    {
        _btnLang.Text = _isJapanese ? "EN" : "日本語";
        _lblVersionBadge.Text = $"v{InstallerEngine.AppVersion}";
        _lblTitle.Text = "FTPDX";

        _toolTip.SetToolTip(_btnThemeLight, _isJapanese ? "ライトテーマ" : "Light Theme");
        _toolTip.SetToolTip(_btnThemeDark, _isJapanese ? "ダークテーマ" : "Dark Theme");
        _toolTip.SetToolTip(_btnLang, _isJapanese ? "English に切替" : "Switch to Japanese");
        _toolTip.SetToolTip(_btnResetDir, _isJapanese ? "既定のインストール先へ戻す" : "Reset to default installation folder");

        _stepBar.StepLabels = _isJapanese
            ? new[] { "設定", _uninstallMode ? "アンインストール" : "インストール", "完了" }
            : new[] { "Configure", _uninstallMode ? "Uninstall" : "Install", "Complete" };
        _stepBar.Invalidate();

        if (!_uninstallMode)
        {
            Text = _isJapanese ? $"FTPDX v{InstallerEngine.AppVersion} セットアップ" : $"FTPDX v{InstallerEngine.AppVersion} Setup";
            _lblSubtitle.Text = _isJapanese
                ? "軽量・高耐久 並列 FTP/FTPS クライアントを Windows へセットアップします（管理者権限不要）。"
                : "Install the lightweight, resilient parallel FTP/FTPS client for the current user (no admin required).";

            _lblDirCaption.Text = _isJapanese ? "インストール先フォルダ" : "Installation Folder";
            _btnBrowse.Text = _isJapanese ? "参照..." : "Browse...";
            _btnResetDir.Text = _isJapanese ? "既定" : "Default";

            _lblOptionsCaption.Text = _isJapanese ? "セットアップオプション" : "Setup Options";
            _chkDesktop.Text = _isJapanese ? "デスクトップにショートカットを作成" : "Create Desktop shortcut";
            _lblDesktopHint.Text = _isJapanese ? "デスクトップからワンクリックで FTPDX を起動できます" : "Launch FTPDX with one click from your Desktop";
            _chkStartMenu.Text = _isJapanese ? "スタートメニューへ登録" : "Add Start Menu shortcuts";
            _lblStartMenuHint.Text = _isJapanese ? "アプリ本体とアンインストーラーをスタートメニューに追加します" : "Adds FTPDX and its uninstaller to the Start Menu";
            _chkStartup.Text = _isJapanese ? "Windows 起動時に自動起動" : "Run FTPDX automatically at Windows startup";
            _lblStartupHint.Text = _isJapanese ? "PC ログイン時に自動で立ち上げ（後から設定変更可能）" : "Starts automatically on sign-in (can be toggled anytime in app)";
            _chkLaunchAfter.Text = _isJapanese ? "インストール完了後に FTPDX を起動" : "Launch FTPDX after installation";
            _lblLaunchHint.Text = _isJapanese ? "完了画面の「完了」をクリックした直後にアプリを開きます" : "Opens FTPDX immediately when you click Finish";
            _lblPortableNote.Text = _isJapanese
                ? "※ インストール不要で使いたい場合は、同梱のポータブル版 FTPDX.exe をそのまま実行できます。"
                : "* Prefer zero installation? You can also run the portable FTPDX.exe directly.";

            _lblProgressHeading.Text = _isJapanese ? "FTPDX をインストールしています..." : "Installing FTPDX...";
            _lblCompleteTitle.Text = _isJapanese ? "インストールが完了しました" : "Installation Complete";
            _lblCompleteBody.Text = _isJapanese
                ? $"FTPDX v{InstallerEngine.AppVersion} のセットアップが正常に完了しました。\nWindows の「アプリと機能」からいつでも安全にアンインストールできます。"
                : $"FTPDX v{InstallerEngine.AppVersion} has been installed successfully.\nYou can cleanly uninstall it anytime from Windows Apps & Features.";
            _lblCompletePathCaption.Text = _isJapanese ? "インストール先:" : "Installed Location:";
            _btnOpenFolder.Text = _isJapanese ? "インストールフォルダを開く" : "Open Installation Folder";
            _chkFinishLaunch.Text = _isJapanese ? "今すぐ FTPDX を起動する" : "Launch FTPDX now";

            _btnSecondary.Text = _isJapanese ? "キャンセル" : "Cancel";
            _btnPrimary.Text = _stage == SetupStage.Completed
                ? (_isJapanese ? "完了" : "Finish")
                : (_isJapanese ? "インストール開始" : "Install Now");
            _lblFooterHint.Text = _isJapanese
                ? "管理者権限不要・ユーザー領域へ安全に配置"
                : "Per-user install • No administrator rights required";
        }
        else
        {
            string targetDir = InstallerEngine.ResolveExistingInstallDir();
            Text = _isJapanese ? $"FTPDX v{InstallerEngine.AppVersion} アンインストール" : $"Uninstall FTPDX v{InstallerEngine.AppVersion}";
            _lblModeBadge.Text = _isJapanese ? "アンインストール" : "Uninstall";
            _lblSubtitle.Text = _isJapanese
                ? "インストール済みの FTPDX 本体、ショートカット、自動起動設定をクリーンに削除します。"
                : "Cleanly remove FTPDX binaries, shortcuts, and Windows startup registration.";

            _lblUninstallCaption.Text = _isJapanese ? "削除対象フォルダ" : "Target Installation Folder";
            _lblUninstallDesc.Text = _isJapanese
                ? "以下のフォルダから FTPDX のプログラムファイルを削除します:"
                : "FTPDX application files will be removed from the folder below:";
            _lblUninstallDir.Text = targetDir;

            _lblUninstallDataCaption.Text = _isJapanese ? "ユーザーデータの扱い" : "User Data & Settings";
            _chkRemoveUserData.Text = _isJapanese
                ? "保存済みブックマーク・設定データ (%AppData%\\FTPDX) も削除する"
                : "Also delete saved bookmarks and settings (%AppData%\\FTPDX)";
            _lblRemoveUserDataHint.Text = _isJapanese
                ? "チェックを外したままにすると、再インストール時にブックマークと設定をそのまま引き継げます。"
                : "Leave unchecked to preserve your bookmarks and preferences for future reinstallation.";
            _lblUninstallSafeNote.Text = _isJapanese
                ? "※ インストール記録にある FTPDX 関連ファイルのみを削除し、無関係なファイルは一切削除しません。"
                : "* Only tracked FTPDX files are removed; unrelated user files are never touched.";

            _lblProgressHeading.Text = _isJapanese ? "FTPDX をアンインストールしています..." : "Uninstalling FTPDX...";
            _lblCompleteTitle.Text = _isJapanese ? "アンインストールが完了しました" : "Uninstallation Complete";
            _lblCompleteBody.Text = _isJapanese
                ? "FTPDX のプログラムファイル・ショートカット・登録情報の削除が完了しました。\nご利用ありがとうございました。"
                : "FTPDX files, shortcuts, and Windows registrations have been removed.\nThank you for using FTPDX.";
            _lblCompletePathCaption.Text = _isJapanese ? "削除対象フォルダ:" : "Removed From:";
            _btnOpenFolder.Visible = false;
            _chkFinishLaunch.Visible = false;

            _btnSecondary.Text = _isJapanese ? "キャンセル" : "Cancel";
            _btnPrimary.Text = _stage == SetupStage.Completed
                ? (_isJapanese ? "閉じる" : "Close")
                : (_isJapanese ? "アンインストール実行" : "Uninstall");
            _lblFooterHint.Text = _isJapanese
                ? "完了後、残存アンインストーラーは自動でクリーンアップされます"
                : "Self-cleanup runs automatically after closing";
        }

        RefreshDirectoryStatus();
        UpdateWrapWidths();
        PerformLayout();
    }

    private void RefreshDirectoryStatus()
    {
        if (_uninstallMode || _stage != SetupStage.Configure) return;

        string raw = _txtInstallDir.Text.Trim();
        bool isUpgrade = InstallerEngine.IsExistingInstallPresent(raw);
        _lblModeBadge.Text = isUpgrade
            ? (_isJapanese ? "上書きアップデート" : "Upgrade")
            : (_isJapanese ? "新規インストール" : "Fresh Install");
        _lblModeBadge.Invalidate();

        if (!_hasPayload)
        {
            _lblDirStatus.ForeColor = Theme.AccentDanger;
            _lblDirStatus.Text = _isJapanese
                ? "⚠ 内蔵ペイロード未同梱です。build.bat または build_installer.bat からビルドしてください。"
                : "⚠ Embedded payload missing. Please build via build.bat or build_installer.bat.";
            _btnPrimary.Enabled = false;
            UpdateFooterAndButtons();
            return;
        }

        try
        {
            string validated = InstallerEngine.ValidateInstallDirectory(raw, _isJapanese);
            InstallerEngine.ValidateTargetDirectoryForInstall(validated, _isJapanese);
            long? freeBytes = InstallerEngine.TryGetDriveFreeBytes(validated);
            string reqText = _estimatedRequiredBytes > 0 ? InstallerEngine.FormatBytes(_estimatedRequiredBytes) : "—";
            string freeText = freeBytes.HasValue ? InstallerEngine.FormatBytes(freeBytes.Value) : "—";
            bool enoughSpace = !freeBytes.HasValue || freeBytes.Value > _estimatedRequiredBytes + 10L * 1024 * 1024;

            if (!enoughSpace)
            {
                _lblDirStatus.ForeColor = Theme.AccentDanger;
                _lblDirStatus.Text = _isJapanese
                    ? $"⚠ 空き容量が不足しています（必要: 約 {reqText} / 空き: {freeText}）"
                    : $"⚠ Insufficient disk space (Required: ~{reqText} / Free: {freeText})";
                _btnPrimary.Enabled = false;
            }
            else
            {
                _lblDirStatus.ForeColor = isUpgrade ? Theme.AccentPrimary : Theme.AccentSuccess;
                _lblDirStatus.Text = _isJapanese
                    ? (isUpgrade
                        ? $"✓ 既存の FTPDX を検出しました（設定・ブックマークを保持して更新 / 必要: 約 {reqText}・空き: {freeText}）"
                        : $"✓ インストール可能なパスです（必要容量: 約 {reqText} / ドライブ空き容量: {freeText}）")
                    : (isUpgrade
                        ? $"✓ Existing FTPDX detected (settings preserved • Required: ~{reqText} • Free: {freeText})"
                        : $"✓ Ready to install (Required: ~{reqText} • Drive Free: {freeText})");
                _btnPrimary.Enabled = !_isBusy;
            }
        }
        catch (Exception ex)
        {
            _lblDirStatus.ForeColor = Theme.AccentDanger;
            _lblDirStatus.Text = $"⚠ {ex.Message}";
            _btnPrimary.Enabled = false;
        }

        UpdateFooterAndButtons();
    }

    private void AppendLog(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        _txtLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
    }

    private void SetBusy(bool busy)
    {
        _isBusy = busy;
        _btnPrimary.Enabled = !busy;
        _btnSecondary.Enabled = !busy;
        _btnLang.Enabled = !busy;
        _btnThemeLight.Enabled = !busy;
        _btnThemeDark.Enabled = !busy;
        StyleButton(_btnThemeLight, isActivePill: !_isDarkTheme);
        StyleButton(_btnThemeDark, isActivePill: _isDarkTheme);
        StyleButton(_btnLang);
        UpdateFooterAndButtons();
    }

    private async Task RunInstallAsync()
    {
        string rawDir = _txtInstallDir.Text.Trim();
        try
        {
            // P2-05: 初回トランザクション書込中断の不完全な .tmp ファイルのみが残留している場合、
            // 勝手に削除せずユーザー承認を得て専用退避フォルダへ安全移動してからインストールを続行できるようにする
            var unverifiedTmps = InstallerEngine.FindUnverifiedOrphanedTxTempFiles(rawDir, _isJapanese);
            if (unverifiedTmps.Count > 0)
            {
                string fileList = string.Join(Environment.NewLine, unverifiedTmps.Select(f => $"  - {Path.GetFileName(f)}"));
                var qDr = MessageBox.Show(
                    this,
                    _isJapanese
                        ? $"前回の初回インストール中断時に残った可能性がある未検証の一時ファイルが見つかりました:\n\n{fileList}\n\nこれらのファイルを削除せず別の退避フォルダへ安全移動してからインストールを続行しますか？"
                        : $"Unverified temporary file(s) from a potentially interrupted initial installation were found:\n\n{fileList}\n\nMove them safely to a quarantine folder (without deleting) and continue installing?",
                    Text,
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);
                if (qDr != DialogResult.Yes) return;
                string quarantinedTo = InstallerEngine.QuarantineUnverifiedTxTempFiles(rawDir, unverifiedTmps, _isJapanese);
                MessageBox.Show(
                    this,
                    _isJapanese
                        ? $"一時ファイルを安全退避しました:\n{quarantinedTo}"
                        : $"Temporary file(s) were safely quarantined to:\n{quarantinedTo}",
                    Text,
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }

            if (InstallerEngine.HasIncompleteTransaction(rawDir, out string txDetail))
            {
                var txDr = MessageBox.Show(
                    this,
                    _isJapanese
                        ? $"前回の未完了インストール痕跡が検出されました:\n{txDetail}\n\n続行して自動修復のうえインストールを実行しますか？"
                        : $"An incomplete previous installation transaction was detected:\n{txDetail}\n\nContinue to automatically recover and install?",
                    Text,
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);
                if (txDr != DialogResult.Yes) return;
            }
            InstallerEngine.ValidateTargetDirectoryForInstall(rawDir, _isJapanese);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var options = new InstallOptions(
            InstallDirectory: rawDir,
            CreateDesktopShortcut: _chkDesktop.Checked,
            CreateStartMenuShortcut: _chkStartMenu.Checked,
            RunAtWindowsStartup: _chkStartup.Checked,
            LaunchAfterInstall: _chkLaunchAfter.Checked,
            IsJapanese: _isJapanese);

        _txtLog.Clear();
        _progressBar.Indeterminate = false;
        _progressBar.Value = 0;
        _lblProgressPercent.Text = "0%";
        _lblProgressDetail.Text = _isJapanese ? "準備中..." : "Preparing...";
        SwitchStage(SetupStage.Running);
        SetBusy(true);
        AppendLog(_isJapanese ? $"インストール先: {rawDir}" : $"Target directory: {rawDir}");

        try
        {
            string installedDir = await Task.Run(() =>
                InstallerEngine.Install(options, (pct, msg) =>
                {
                    try
                    {
                        BeginInvoke(() =>
                        {
                            int clamped = Math.Clamp(pct, 0, 100);
                            _progressBar.Value = clamped;
                            _lblProgressPercent.Text = $"{clamped}%";
                            _lblProgressDetail.Text = msg;
                            AppendLog(msg);
                        });
                    }
                    catch { }
                }));

            _completedInstallDir = installedDir;
            _progressBar.Value = 100;
            _lblProgressPercent.Text = "100%";
            _lblCompletePath.Text = installedDir;
            _chkFinishLaunch.Checked = options.LaunchAfterInstall;
            _chkFinishLaunch.Visible = true;
            _btnOpenFolder.Visible = true;

            SetBusy(false);
            SwitchStage(SetupStage.Completed);
            ApplyLocalization();
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] {ex.Message}");
            _lblProgressDetail.Text = _isJapanese ? $"エラー: {ex.Message}" : $"Error: {ex.Message}";
            SetBusy(false);
            MessageBox.Show(
                this,
                _isJapanese ? $"インストールに失敗しました:\n{ex.Message}" : $"Installation failed:\n{ex.Message}",
                Text,
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            SwitchStage(SetupStage.Configure);
            RefreshDirectoryStatus();
        }
    }

    private async Task RunUninstallAsync()
    {
        string targetDir = InstallerEngine.ResolveExistingInstallDir();
        var recCheck = InstallerEngine.CheckPendingRecoveryJournal(_isJapanese);
        string recWarningLine = recCheck.HasUnresolvedOrUnreadableJournal
            ? $"\n\n⚠ {recCheck.WarningMessage}"
            : "";

        var dr = MessageBox.Show(
            this,
            _isJapanese
                ? $"FTPDX をアンインストールしますか？\n\n対象フォルダ:\n{targetDir}" +
                  (_chkRemoveUserData.Checked ? "\n\n※保存済みブックマーク・設定データも削除されます（未解決の復旧ジャーナルは自動保護されます）。" : "\n\n※保存済みブックマーク・設定データは保持されます。") +
                  recWarningLine
                : $"Uninstall FTPDX from the folder below?\n\n{targetDir}" +
                  (_chkRemoveUserData.Checked ? "\n\n* Saved bookmarks and settings will ALSO be deleted (unresolved recovery journals are preserved automatically)." : "\n\n* Saved bookmarks and settings will be preserved.") +
                  recWarningLine,
            Text,
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);

        if (dr != DialogResult.Yes) return;

        bool removeData = _chkRemoveUserData.Checked;
        _txtLog.Clear();
        _progressBar.Indeterminate = true;
        _lblProgressPercent.Text = "";
        _lblProgressDetail.Text = _isJapanese ? "アンインストールを開始しています..." : "Starting uninstallation...";
        SwitchStage(SetupStage.Running);
        SetBusy(true);
        AppendLog(_isJapanese ? $"対象フォルダ: {targetDir}" : $"Target directory: {targetDir}");

        try
        {
            var outcome = await Task.Run(() =>
                InstallerEngine.Uninstall(targetDir, removeData, _isJapanese, status =>
                {
                    try
                    {
                        BeginInvoke(() =>
                        {
                            _lblProgressDetail.Text = status;
                            AppendLog(status);
                        });
                    }
                    catch { }
                }));

            _uninstallOutcome = outcome;
            _progressBar.Indeterminate = false;
            _progressBar.Value = 100;
            _lblProgressPercent.Text = "100%";
            _lblCompletePath.Text = outcome.InstallDirectory;

            if (!string.IsNullOrWhiteSpace(outcome.DeferredCleanupWarning))
            {
                AppendLog($"[WARNING] {outcome.DeferredCleanupWarning}");
                MessageBox.Show(this, outcome.DeferredCleanupWarning, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            SetBusy(false);
            SwitchStage(SetupStage.Completed);
            ApplyLocalization();
        }
        catch (Exception ex)
        {
            _progressBar.Indeterminate = false;
            AppendLog($"[ERROR] {ex.Message}");
            _lblProgressDetail.Text = _isJapanese ? $"エラー: {ex.Message}" : $"Error: {ex.Message}";
            SetBusy(false);
            MessageBox.Show(
                this,
                _isJapanese ? $"アンインストールに失敗しました:\n{ex.Message}" : $"Uninstallation failed:\n{ex.Message}",
                Text,
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            SwitchStage(SetupStage.Configure);
        }
    }

    // v2.7.39: WinForms 実 HWND レイアウト回帰テスト用（本番動作非変更・読取専用／レイアウト再実行のみ）
    internal Panel HeaderPanelForTest => _headerPanel;
    internal Panel ContentHostForTest => _contentHost;
    internal Panel FooterPanelForTest => _footerPanel;
    internal Label FooterHintLabelForTest => _lblFooterHint;
    internal Button PrimaryButtonForTest => _btnPrimary;
    internal Button SecondaryButtonForTest => _btnSecondary;
    internal bool IsSecondaryButtonShownForStageForTest => _stage != SetupStage.Completed;
    internal Rectangle GetControlBoundsInFooterPanelForTest(Control ctrl)
    {
        int x = ctrl.Left;
        int y = ctrl.Top;
        Control? cur = ctrl.Parent;
        while (cur != null && !ReferenceEquals(cur, _footerPanel))
        {
            x += cur.Left;
            y += cur.Top;
            cur = cur.Parent;
        }
        return new Rectangle(x, y, ctrl.Width, ctrl.Height);
    }
    internal void ApplyLayoutForTest(int clientWidth, int clientHeight)
    {
        _ = Handle;
        MinimumSize = Size.Empty;
        MaximumSize = Size.Empty;
        ClientSize = new Size(clientWidth, clientHeight);
        UpdateWrapWidths();
        PerformLayout();
    }
    internal void FitWindowToContentForTest()
    {
        _ = Handle;
        ApplyDpiMetrics();
        FitWindowToContent(centerOnScreen: false);
    }
    internal Label HeaderSubtitleLabelForTest => _lblSubtitle;
    internal Label DirStatusLabelForTest => _lblDirStatus;
    internal Control ProgressBarForTest => _progressBar;
    internal TextBox LogTextBoxForTest => _txtLog;
    internal Rectangle GetControlBoundsInHeaderPanelForTest(Control ctrl)
    {
        int x = ctrl.Left;
        int y = ctrl.Top;
        Control? cur = ctrl.Parent;
        while (cur != null && !ReferenceEquals(cur, _headerPanel))
        {
            x += cur.Left;
            y += cur.Top;
            cur = cur.Parent;
        }
        return new Rectangle(x, y, ctrl.Width, ctrl.Height);
    }
    internal void SwitchToRunningStageForTest()
    {
        SwitchStage(SetupStage.Running);
        ApplyLocalization();
    }
    internal void SwitchToCompletedStageForTest()
    {
        SwitchStage(SetupStage.Completed);
        ApplyLocalization();
    }
    internal void SetInstallDirTextForTest(string pathText)
    {
        _txtInstallDir.Text = pathText;
        RefreshDirectoryStatus();
        UpdateWrapWidths();
        PerformLayout();
    }
    internal void ToggleLanguageForTest()
    {
        _isJapanese = !_isJapanese;
        ApplyLocalization();
    }
}
