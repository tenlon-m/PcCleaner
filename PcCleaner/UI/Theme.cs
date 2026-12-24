using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace PcCleaner.UI;

/// <summary>统一配色与控件工厂，保持界面干净一致。</summary>
public static class Theme
{
    public static readonly Color Bg = Color.FromArgb(244, 246, 250);
    public static readonly Color Card = Color.White;
    public static readonly Color Primary = Color.FromArgb(47, 107, 255);
    public static readonly Color PrimaryHover = Color.FromArgb(30, 82, 210);
    public static readonly Color Danger = Color.FromArgb(224, 74, 74);
    public static readonly Color Ok = Color.FromArgb(40, 158, 96);
    public static readonly Color Careful = Color.FromArgb(203, 126, 18);   // 「看情况」用琥珀色，和绿/红区分开
    public static readonly Color Text = Color.FromArgb(31, 35, 41);
    public static readonly Color SubText = Color.FromArgb(108, 117, 132);
    public static readonly Color Border = Color.FromArgb(226, 231, 240);
    public static readonly Color NavBg = Color.FromArgb(23, 32, 51);
    public static readonly Color NavHover = Color.FromArgb(38, 52, 78);

    public static Font Text9 => new("Microsoft YaHei UI", 9.5f);
    public static Font Text10 => new("Microsoft YaHei UI", 10f);
    public static Font Text112 => new("Microsoft YaHei UI", 11.5f, FontStyle.Bold);
    public static Font Bold9 => new("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
    public static Font Small => new("Microsoft YaHei UI", 8.5f);
    public static Font Big15 => new("Microsoft YaHei UI", 15f, FontStyle.Bold);

    public static Button PrimaryButton(string text, int width = 116, int height = 34)
    {
        var b = BaseButton(text, width, height);
        b.BackColor = Primary;
        b.ForeColor = Color.White;
        b.FlatAppearance.MouseOverBackColor = PrimaryHover;
        b.FlatAppearance.BorderSize = 0;
        return b;
    }

    public static Button GhostButton(string text, int width = 116, int height = 34)
    {
        var b = BaseButton(text, width, height);
        b.BackColor = Color.White;
        b.ForeColor = Text;
        b.FlatAppearance.BorderColor = Border;
        b.FlatAppearance.BorderSize = 1;
        b.FlatAppearance.MouseOverBackColor = Color.FromArgb(240, 244, 252);
        return b;
    }

    public static Button DangerButton(string text, int width = 116, int height = 34)
    {
        var b = BaseButton(text, width, height);
        b.BackColor = Color.White;
        b.ForeColor = Danger;
        b.FlatAppearance.BorderColor = Color.FromArgb(245, 198, 198);
        b.FlatAppearance.BorderSize = 1;
        b.FlatAppearance.MouseOverBackColor = Color.FromArgb(253, 240, 240);
        return b;
    }

    private static Button BaseButton(string text, int width, int height)
    {
        return new Button
        {
            Text = text,
            Width = width,
            Height = height,
            FlatStyle = FlatStyle.Flat,
            Font = Text9,
            Cursor = Cursors.Hand,
            UseVisualStyleBackColor = false,
            Margin = new Padding(0, 0, 10, 0)
        };
    }

    public static Label Label(string text, bool sub = false, Font font = null)
    {
        return new Label
        {
            Text = text,
            AutoSize = true,
            Font = font ?? (sub ? Small : Text9),
            ForeColor = sub ? SubText : Text,
            BackColor = Color.Transparent
        };
    }

    public static Panel CardPanel()
    {
        return new Panel
        {
            BackColor = Card,
            Padding = new Padding(16),
            Margin = new Padding(0, 0, 0, 12)
        };
    }

    public static void StyleListView(ListView lv)
    {
        lv.View = View.Details;
        lv.FullRowSelect = true;
        lv.GridLines = false;
        lv.BorderStyle = BorderStyle.FixedSingle;
        lv.Font = Text9;
        lv.BackColor = Color.White;
        lv.ForeColor = Text;
        lv.HeaderStyle = ColumnHeaderStyle.Nonclickable;
        lv.MultiSelect = false;
        lv.HideSelection = false;
    }

    public static GraphicsPath RoundedRect(Rectangle rect, int radius)
    {
        var path = new GraphicsPath();
        int d = Math.Max(2, radius * 2);
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseAllFigures();
        return path;
    }
}

/// <summary>磁盘占用可视化条（C 盘总容量 / 已用 / 剩余）。</summary>
public sealed class DiskBar : Control
{
    private long _total;
    private long _free;

    public string Caption { get; set; } = "C 盘";

    public DiskBar()
    {
        DoubleBuffered = true;
        Height = 62;
        BackColor = Theme.NavBg;
    }

    public void SetData(long total, long free)
    {
        _total = total;
        _free = free;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        long used = Math.Max(0, _total - _free);
        double ratio = _total <= 0 ? 0 : Math.Min(1.0, (double)used / _total);

        using var titleFont = Theme.Text112;
        using var smallFont = Theme.Small;
        using var boldFont = Theme.Bold9;

        g.DrawString(Caption, titleFont, Brushes.White, -2, 0);

        if (_total <= 0)
        {
            g.DrawString("读取中…", smallFont, new SolidBrush(Color.FromArgb(200, 212, 230)), 0, 26);
            return;
        }

        // 右上角：剩余空间（空间紧张时标红）
        bool tight = ratio > 0.9;
        var freeText = tight ? $"空间紧张 · 剩余 {Core.Fmt.Size(_free)}" : $"剩余 {Core.Fmt.Size(_free)}";
        var freeBrush = new SolidBrush(tight ? Color.FromArgb(255, 150, 140) : Color.FromArgb(150, 220, 180));
        var freeSize = g.MeasureString(freeText, boldFont);
        g.DrawString(freeText, boldFont, freeBrush, Width - freeSize.Width + 2, 4);

        var barRect = new Rectangle(0, 30, Width, 12);
        using (var bgPath = Theme.RoundedRect(barRect, 6))
        using (var bgBrush = new SolidBrush(Color.FromArgb(56, 255, 255, 255)))
            g.FillPath(bgBrush, bgPath);

        if (ratio > 0)
        {
            int fillW = Math.Max(8, (int)(barRect.Width * ratio));
            var fillRect = new Rectangle(barRect.X, barRect.Y, fillW, barRect.Height);
            using var fillPath = Theme.RoundedRect(fillRect, 6);
            var color = ratio > 0.9 ? Color.FromArgb(255, 120, 110)
                : ratio > 0.75 ? Color.FromArgb(255, 183, 77)
                : Color.FromArgb(120, 200, 255);
            using var fillBrush = new SolidBrush(color);
            g.FillPath(fillBrush, fillPath);
        }

        g.DrawString($"已用 {Core.Fmt.Size(used)} / 共 {Core.Fmt.Size(_total)}", smallFont,
            new SolidBrush(Color.FromArgb(178, 192, 212)), -1, 46);
    }
}
