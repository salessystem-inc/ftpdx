using System;
using System.Collections;
using System.Drawing;
using System.Windows.Forms;

namespace FTPDX;

public record UiTheme(
    string Name,
    Color BgWindow,
    Color BgPanel,
    Color BgSubPanel,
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
    public static readonly UiTheme Dark = new(
        Name: "Dark",
        BgWindow: Color.FromArgb(20, 22, 28),
        BgPanel: Color.FromArgb(29, 32, 41),
        BgSubPanel: Color.FromArgb(35, 39, 49),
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

    public static readonly UiTheme Light = new(
        Name: "Light",
        BgWindow: Color.FromArgb(241, 245, 249),
        BgPanel: Color.FromArgb(255, 255, 255),
        BgSubPanel: Color.FromArgb(248, 250, 252),
        BgInput: Color.FromArgb(255, 255, 255),
        BgList: Color.FromArgb(255, 255, 255),
        TextPrimary: Color.FromArgb(15, 23, 42),
        TextSecondary: Color.FromArgb(100, 116, 139),
        AccentPrimary: Color.FromArgb(37, 99, 235),
        AccentSuccess: Color.FromArgb(22, 163, 74),
        AccentDanger: Color.FromArgb(220, 38, 38),
        AccentWarning: Color.FromArgb(217, 119, 6),
        BorderColor: Color.FromArgb(203, 213, 225),
        ButtonBg: Color.FromArgb(241, 245, 249),
        ButtonHover: Color.FromArgb(226, 232, 240)
    );

    public static void StyleButton(Button btn, UiTheme theme, Color? accent = null)
    {
        btn.FlatStyle = FlatStyle.Flat;
        btn.FlatAppearance.BorderSize = 1;
        btn.Cursor = Cursors.Hand;
        if (accent.HasValue)
        {
            btn.BackColor = accent.Value;
            btn.ForeColor = Color.White;
            btn.FlatAppearance.BorderColor = accent.Value;
            btn.FlatAppearance.MouseOverBackColor = ControlPaint.Light(accent.Value, 0.12f);
        }
        else
        {
            btn.BackColor = theme.ButtonBg;
            btn.ForeColor = theme.TextPrimary;
            btn.FlatAppearance.BorderColor = theme.BorderColor;
            btn.FlatAppearance.MouseOverBackColor = theme.ButtonHover;
        }
    }
}

/// <summary>
/// 大量ファイル描画時のチラつきと遅延を抑えるダブルバッファリング対応 ListView
/// </summary>
public class BufferedListView : ListView
{
    public BufferedListView()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
    }
}

/// <summary>
/// ListView 列ソート用コンパレータ（フォルダ優先・サイズ数値順・日時順・名前タイブレーク対応）
/// </summary>
public class FileListSorter : IComparer
{
    public int SortColumn { get; set; } = 0;
    public SortOrder Order { get; set; } = SortOrder.Ascending;

    public int Compare(object? x, object? y)
    {
        if (x is not ListViewItem lx || y is not ListViewItem ly) return 0;

        bool xIsDir = lx.SubItems.Count > 1 && lx.SubItems[1].Text == "フォルダ";
        bool yIsDir = ly.SubItems.Count > 1 && ly.SubItems[1].Text == "フォルダ";

        // 常にフォルダを上位に表示
        if (xIsDir != yIsDir) return xIsDir ? -1 : 1;

        int result;
        if (SortColumn == 2)
        {
            long sx = lx.SubItems.Count > 2 && lx.SubItems[2].Tag is long a ? a : 0;
            long sy = ly.SubItems.Count > 2 && ly.SubItems[2].Tag is long b ? b : 0;
            result = sx.CompareTo(sy);
        }
        else if (SortColumn == 3)
        {
            DateTime dx = lx.SubItems.Count > 3 && lx.SubItems[3].Tag is DateTime a ? a : DateTime.MinValue;
            DateTime dy = ly.SubItems.Count > 3 && ly.SubItems[3].Tag is DateTime b ? b : DateTime.MinValue;
            result = dx.CompareTo(dy);
        }
        else
        {
            string tx = SortColumn < lx.SubItems.Count ? lx.SubItems[SortColumn].Text : "";
            string ty = SortColumn < ly.SubItems.Count ? ly.SubItems[SortColumn].Text : "";
            result = StringComparer.OrdinalIgnoreCase.Compare(tx, ty);
        }

        // 同値の場合は名前昇順で安定化
        if (result == 0 && SortColumn != 0)
        {
            result = StringComparer.OrdinalIgnoreCase.Compare(lx.Text, ly.Text);
        }

        return Order == SortOrder.Descending ? -result : result;
    }
}
