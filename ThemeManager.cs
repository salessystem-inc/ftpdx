using System;
using System.Collections;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace FTPDX;

public sealed class ParentDirectorySentinel
{
    public static readonly ParentDirectorySentinel Instance = new();
    private ParentDirectorySentinel() { }
}

public record UiTheme(
    string Name,
    Color BgWindow,
    Color BgPanel,
    Color BgSubPanel,
    Color BgPaneBanner,
    Color BgInput,
    Color BgList,
    Color TextPrimary,
    Color TextSecondary,
    Color AccentPrimary,
    Color AccentSuccess,
    Color AccentDanger,
    Color AccentWarning,
    Color BorderColor,
    Color ButtonBg,
    Color ButtonHover
);

public static class ThemeManager
{
    public static readonly UiTheme Light = new(
        Name: "Light",
        BgWindow: Color.FromArgb(240, 244, 249),
        BgPanel: Color.FromArgb(255, 255, 255),
        BgSubPanel: Color.FromArgb(246, 248, 252),
        BgPaneBanner: Color.FromArgb(232, 240, 252),
        BgInput: Color.FromArgb(255, 255, 255),
        BgList: Color.FromArgb(255, 255, 255),
        TextPrimary: Color.FromArgb(22, 30, 46),
        TextSecondary: Color.FromArgb(88, 102, 124),
        AccentPrimary: Color.FromArgb(37, 99, 235),
        AccentSuccess: Color.FromArgb(22, 163, 74),
        AccentDanger: Color.FromArgb(220, 38, 38),
        AccentWarning: Color.FromArgb(217, 119, 6),
        BorderColor: Color.FromArgb(203, 213, 225),
        ButtonBg: Color.FromArgb(244, 247, 251),
        ButtonHover: Color.FromArgb(226, 234, 245)
    );

    public static readonly UiTheme Dark = new(
        Name: "Dark",
        BgWindow: Color.FromArgb(20, 22, 28),
        BgPanel: Color.FromArgb(29, 32, 41),
        BgSubPanel: Color.FromArgb(35, 39, 49),
        BgPaneBanner: Color.FromArgb(38, 45, 62),
        BgInput: Color.FromArgb(43, 47, 59),
        BgList: Color.FromArgb(25, 28, 35),
        TextPrimary: Color.FromArgb(236, 240, 246),
        TextSecondary: Color.FromArgb(156, 166, 182),
        AccentPrimary: Color.FromArgb(59, 130, 246),
        AccentSuccess: Color.FromArgb(34, 197, 94),
        AccentDanger: Color.FromArgb(239, 68, 68),
        AccentWarning: Color.FromArgb(245, 158, 11),
        BorderColor: Color.FromArgb(56, 62, 77),
        ButtonBg: Color.FromArgb(48, 54, 68),
        ButtonHover: Color.FromArgb(63, 71, 89)
    );

    public static void StyleButton(Button btn, UiTheme theme, Color? accent = null)
    {
        btn.FlatStyle = FlatStyle.Flat;
        btn.FlatAppearance.BorderSize = 1;
        btn.UseVisualStyleBackColor = false;
        btn.TextAlign = ContentAlignment.MiddleCenter;

        if (!btn.Enabled)
        {
            bool isDark = theme.Name == "Dark";
            btn.Cursor = Cursors.Default;
            btn.BackColor = isDark ? Color.FromArgb(40, 44, 54) : Color.FromArgb(224, 230, 238);
            btn.ForeColor = isDark ? Color.FromArgb(105, 114, 130) : Color.FromArgb(142, 152, 168);
            btn.FlatAppearance.BorderColor = isDark ? Color.FromArgb(52, 57, 70) : Color.FromArgb(204, 212, 224);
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
        }
        else
        {
            btn.BackColor = theme.ButtonBg;
            btn.ForeColor = theme.TextPrimary;
            btn.FlatAppearance.BorderColor = theme.BorderColor;
            btn.FlatAppearance.MouseOverBackColor = theme.ButtonHover;
        }
    }

    public static ImageList CreateFileIcons()
    {
        var list = new ImageList
        {
            ImageSize = new Size(16, 16),
            ColorDepth = ColorDepth.Depth32Bit
        };
        list.Images.Add("up", DrawUpFolderIcon());
        list.Images.Add("folder", DrawFolderIcon());
        list.Images.Add("file", DrawFileIcon());
        return list;
    }

    /// <summary>
    /// 上部メニューバー用の高DPI対応 太陽アイコン（ライトモード切替）
    /// </summary>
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
        Color coreColor = isActive
            ? Color.FromArgb(250, 192, 36)
            : sunColor;

        using var rayPen = new Pen(sunColor, 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        using var coreBrush = new SolidBrush(coreColor);
        using var corePen = new Pen(sunColor, 1.1f);

        float cx = 7.5f, cy = 7.5f;
        for (int i = 0; i < 8; i++)
        {
            double rad = i * Math.PI / 4.0;
            float x1 = cx + (float)(Math.Cos(rad) * 4.7);
            float y1 = cy + (float)(Math.Sin(rad) * 4.7);
            float x2 = cx + (float)(Math.Cos(rad) * 6.8);
            float y2 = cy + (float)(Math.Sin(rad) * 6.8);
            g.DrawLine(rayPen, x1, y1, x2, y2);
        }

        g.FillEllipse(coreBrush, cx - 3.1f, cy - 3.1f, 6.2f, 6.2f);
        g.DrawEllipse(corePen, cx - 3.1f, cy - 3.1f, 6.2f, 6.2f);
        return bmp;
    }

    /// <summary>
    /// 上部メニューバー用の高DPI対応 三日月アイコン（ダークモード切替）
    /// </summary>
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

    /// <summary>
    /// 上部メニューバー用の高DPI対応 地球アイコン（言語切替）
    /// </summary>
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

    private static Bitmap DrawFolderIcon()
    {
        var bmp = new Bitmap(16, 16);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        using var tabBrush = new SolidBrush(Color.FromArgb(228, 174, 48));
        using var bodyBrush = new SolidBrush(Color.FromArgb(248, 206, 84));
        using var borderPen = new Pen(Color.FromArgb(184, 134, 24), 1f);

        g.FillRectangle(tabBrush, 1, 3, 6, 3);
        g.FillRectangle(bodyBrush, 1, 5, 13, 9);
        g.DrawRectangle(borderPen, 1, 5, 13, 9);
        g.DrawLine(borderPen, 1, 3, 7, 3);
        g.DrawLine(borderPen, 1, 3, 1, 5);
        g.DrawLine(borderPen, 7, 3, 8, 5);
        return bmp;
    }

    private static Bitmap DrawUpFolderIcon()
    {
        var bmp = DrawFolderIcon();
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var arrowPen = new Pen(Color.FromArgb(30, 96, 210), 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLine(arrowPen, 8, 12, 8, 7);
        g.DrawLine(arrowPen, 5, 9, 8, 6);
        g.DrawLine(arrowPen, 11, 9, 8, 6);
        return bmp;
    }

    private static Bitmap DrawFileIcon()
    {
        var bmp = new Bitmap(16, 16);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        var body = new Point[] { new(3, 1), new(10, 1), new(13, 4), new(13, 14), new(3, 14) };
        using var fill = new SolidBrush(Color.FromArgb(250, 252, 255));
        using var corner = new SolidBrush(Color.FromArgb(209, 220, 236));
        using var pen = new Pen(Color.FromArgb(120, 138, 164), 1f);
        using var linePen = new Pen(Color.FromArgb(180, 194, 214), 1f);

        g.FillPolygon(fill, body);
        g.FillPolygon(corner, new Point[] { new(10, 1), new(13, 4), new(10, 4) });
        g.DrawPolygon(pen, body);
        g.DrawLine(linePen, 5, 7, 11, 7);
        g.DrawLine(linePen, 5, 10, 11, 10);
        return bmp;
    }
}

public class BufferedListView : ListView
{
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private bool _suppressNextItemCheck;
    private bool _inHandleCreation;

    public BufferedListView()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
    }

    /// <summary>
    /// ハンドル生成中の LVS_EX_CHECKBOXES 初期化に伴う LVN_ITEMCHANGED 通知で
    /// Items[index] / e.Item が未登録(null)になり NullReferenceException が発生するのを防止する。
    /// </summary>
    protected override void OnHandleCreated(EventArgs e)
    {
        _inHandleCreation = true;
        try
        {
            base.OnHandleCreated(e);
        }
        finally
        {
            _inHandleCreation = false;
        }
    }

    /// <summary>
    /// CheckBoxes=true の ListView で行ダブルクリック時にチェック状態が意図せず反転する
    /// Win32 標準挙動を抑止する（チェックボックス自体のクリックは通常通り動作）。
    /// </summary>
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_LBUTTONDBLCLK && CheckBoxes && IsHandleCreated)
        {
            int lParam = unchecked((int)m.LParam.ToInt64());
            int x = (short)(lParam & 0xFFFF);
            int y = (short)((lParam >> 16) & 0xFFFF);
            var hit = HitTest(x, y);
            if (hit != null && hit.Location != ListViewHitTestLocations.StateImage)
            {
                _suppressNextItemCheck = true;
                try
                {
                    base.WndProc(ref m);
                }
                finally
                {
                    _suppressNextItemCheck = false;
                }
                return;
            }
        }
        base.WndProc(ref m);
    }

    protected override void OnItemCheck(ItemCheckEventArgs ice)
    {
        if (_inHandleCreation)
        {
            return;
        }
        if (_suppressNextItemCheck)
        {
            ice.NewValue = ice.CurrentValue;
            return;
        }
        if (IsHandleCreated && ice.Index >= 0 && ice.Index < Items.Count)
        {
            ListViewItem? item = null;
            try { item = Items[ice.Index]; } catch { }
            if (item != null &&
                ReferenceEquals(item.Tag, ParentDirectorySentinel.Instance) &&
                ice.NewValue == CheckState.Checked)
            {
                ice.NewValue = CheckState.Unchecked;
                return;
            }
        }
        base.OnItemCheck(ice);
    }

    protected override void OnItemChecked(ItemCheckedEventArgs e)
    {
        if (_inHandleCreation || e?.Item == null)
        {
            return;
        }
        base.OnItemChecked(e);
    }
}

/// <summary>
/// プレビュー一覧などの汎用ソートコンパレータ（Tag に long/int があれば数値比較）
/// </summary>
public class GenericListViewSorter : IComparer
{
    public int SortColumn { get; set; } = 0;
    public SortOrder Order { get; set; } = SortOrder.Ascending;

    public int Compare(object? x, object? y)
    {
        if (x is not ListViewItem lx || y is not ListViewItem ly) return 0;

        int result;
        object? txTag = SortColumn < lx.SubItems.Count ? lx.SubItems[SortColumn].Tag : null;
        object? tyTag = SortColumn < ly.SubItems.Count ? ly.SubItems[SortColumn].Tag : null;

        if (txTag is long la && tyTag is long lb)
        {
            result = la.CompareTo(lb);
        }
        else if (txTag is int ia && tyTag is int ib)
        {
            result = ia.CompareTo(ib);
        }
        else
        {
            string sx = SortColumn < lx.SubItems.Count ? lx.SubItems[SortColumn].Text : "";
            string sy = SortColumn < ly.SubItems.Count ? ly.SubItems[SortColumn].Text : "";
            result = StringComparer.OrdinalIgnoreCase.Compare(sx, sy);
        }

        if (result == 0 && SortColumn != 0)
        {
            result = StringComparer.OrdinalIgnoreCase.Compare(lx.Text, ly.Text);
        }

        return Order == SortOrder.Descending ? -result : result;
    }
}

/// <summary>
/// ListView 列ソート用コンパレータ（言語非依存）
/// 列構成: 0=名前, 1=サイズ, 2=更新日時, 3=種類
/// </summary>
public class FileListSorter : IComparer
{
    public int SortColumn { get; set; } = 0;
    public SortOrder Order { get; set; } = SortOrder.Ascending;

    public int Compare(object? x, object? y)
    {
        if (x is not ListViewItem lx || y is not ListViewItem ly) return 0;

        bool xIsParent = ReferenceEquals(lx.Tag, ParentDirectorySentinel.Instance);
        bool yIsParent = ReferenceEquals(ly.Tag, ParentDirectorySentinel.Instance);
        if (xIsParent != yIsParent) return xIsParent ? -1 : 1;

        bool xIsDir = lx.ImageIndex == 1 || (lx.SubItems.Count > 3 && lx.SubItems[3].Tag is true);
        bool yIsDir = ly.ImageIndex == 1 || (ly.SubItems.Count > 3 && ly.SubItems[3].Tag is true);
        if (xIsDir != yIsDir) return xIsDir ? -1 : 1;

        int result;
        if (SortColumn == 1)
        {
            long sx = lx.SubItems.Count > 1 && lx.SubItems[1].Tag is long a ? a : 0;
            long sy = ly.SubItems.Count > 1 && ly.SubItems[1].Tag is long b ? b : 0;
            result = sx.CompareTo(sy);
        }
        else if (SortColumn == 2)
        {
            DateTime dx = lx.SubItems.Count > 2 && lx.SubItems[2].Tag is DateTime a ? a : DateTime.MinValue;
            DateTime dy = ly.SubItems.Count > 2 && ly.SubItems[2].Tag is DateTime b ? b : DateTime.MinValue;
            result = dx.CompareTo(dy);
        }
        else if (SortColumn == 4)
        {
            int px = lx.SubItems.Count > 4 && lx.SubItems[4].Tag is int a ? a : -1;
            int py = ly.SubItems.Count > 4 && ly.SubItems[4].Tag is int b ? b : -1;
            result = px.CompareTo(py);
        }
        else
        {
            string tx = SortColumn < lx.SubItems.Count ? lx.SubItems[SortColumn].Text : "";
            string ty = SortColumn < ly.SubItems.Count ? ly.SubItems[SortColumn].Text : "";
            result = StringComparer.OrdinalIgnoreCase.Compare(tx, ty);
        }

        if (result == 0 && SortColumn != 0)
        {
            result = StringComparer.OrdinalIgnoreCase.Compare(lx.Text, ly.Text);
        }

        return Order == SortOrder.Descending ? -result : result;
    }
}

public class ThemedColorTable : ProfessionalColorTable
{
    private readonly UiTheme _t;
    public ThemedColorTable(UiTheme theme) => _t = theme;

    public override Color MenuStripGradientBegin => _t.BgPanel;
    public override Color MenuStripGradientEnd => _t.BgPanel;
    public override Color ToolStripDropDownBackground => _t.BgPanel;
    public override Color ImageMarginGradientBegin => _t.BgSubPanel;
    public override Color ImageMarginGradientMiddle => _t.BgSubPanel;
    public override Color ImageMarginGradientEnd => _t.BgSubPanel;
    public override Color MenuBorder => _t.BorderColor;
    public override Color MenuItemBorder => _t.AccentPrimary;
    public override Color MenuItemSelected => _t.ButtonHover;
    public override Color MenuItemSelectedGradientBegin => _t.ButtonHover;
    public override Color MenuItemSelectedGradientEnd => _t.ButtonHover;
    public override Color MenuItemPressedGradientBegin => _t.BgSubPanel;
    public override Color MenuItemPressedGradientEnd => _t.BgSubPanel;
    public override Color ButtonSelectedBorder => _t.AccentPrimary;
    public override Color ButtonSelectedHighlight => _t.ButtonHover;
    public override Color ButtonSelectedGradientBegin => _t.ButtonHover;
    public override Color ButtonSelectedGradientMiddle => _t.ButtonHover;
    public override Color ButtonSelectedGradientEnd => _t.ButtonHover;
    public override Color ButtonCheckedHighlight => _t.BgPaneBanner;
    public override Color ButtonCheckedHighlightBorder => _t.AccentPrimary;
    public override Color ButtonCheckedGradientBegin => _t.BgPaneBanner;
    public override Color ButtonCheckedGradientMiddle => _t.BgPaneBanner;
    public override Color ButtonCheckedGradientEnd => _t.BgPaneBanner;
    public override Color ButtonPressedGradientBegin => _t.BgSubPanel;
    public override Color ButtonPressedGradientMiddle => _t.BgSubPanel;
    public override Color ButtonPressedGradientEnd => _t.BgSubPanel;
    public override Color CheckBackground => _t.BgPaneBanner;
    public override Color CheckSelectedBackground => _t.ButtonHover;
    public override Color CheckPressedBackground => _t.BgSubPanel;
    public override Color StatusStripGradientBegin => _t.BgSubPanel;
    public override Color StatusStripGradientEnd => _t.BgSubPanel;
    public override Color ToolStripBorder => _t.BorderColor;
    public override Color SeparatorDark => _t.BorderColor;
    public override Color SeparatorLight => _t.BgPanel;
}
