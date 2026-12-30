using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using PcCleaner.Core;
using PcCleaner.Migrate;

namespace PcCleaner.UI;

/// <summary>
/// 目录级空间分析：Treemap 色块 + 明细列表，点色块或列表可以逐层下钻。
/// 用途是回答"这 60GB 到底被谁吃了"，比"只列大文件"更直观：一眼看出哪个一级目录最大，
/// 点进去再看它内部谁最大，最后落到具体文件，再决定清理 / 迁移 / 加排除。
/// </summary>
public sealed class SpaceMapDialog : Form
{
    private readonly TextBox _path = new();
    private readonly Panel _map = new();
    private readonly ListView _list = new();
    private readonly Label _phase = new();
    private readonly List<SizeNode> _nodes = new();
    private readonly List<(RectangleF rect, SizeNode node)> _rects = new();
    private readonly Stack<string> _history = new();
    private CancellationTokenSource _cts;
    private bool _busy;
    private SizeNode _hover;

    // 色块配色：冷暖交替，相邻块不容易糊成一片
    private static readonly Color[] Palette =
    {
        Color.FromArgb(47, 107, 255), Color.FromArgb(64, 158, 255), Color.FromArgb(40, 158, 96),
        Color.FromArgb(11, 178, 148), Color.FromArgb(230, 160, 30), Color.FromArgb(224, 112, 74),
        Color.FromArgb(150, 110, 220), Color.FromArgb(96, 130, 200), Color.FromArgb(120, 170, 70),
        Color.FromArgb(200, 90, 140)
    };

    public SpaceMapDialog(string startPath = null)
    {
        Text = "目录空间分析";
        ClientSize = new Size(1080, 640);
        MinimumSize = new Size(880, 520);
        StartPosition = FormStartPosition.CenterParent;
        Font = Theme.Text9;
        BackColor = Theme.Bg;

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(10) };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 40f));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 40f));

        var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        var btnUp = Theme.GhostButton("上一级", 84, 30);
        btnUp.Click += (s, e) => GoUp();
        var btnScan = Theme.PrimaryButton("重新统计", 100, 30);
        btnScan.Click += (s, e) => _ = ScanAsync(_path.Text);
        var btnOpen = Theme.GhostButton("打开位置", 92, 30);
        btnOpen.Click += (s, e) => OpenDir(_path.Text);
        var btnDrive = Theme.GhostButton("切换分区", 96, 30);
        btnDrive.Click += (s, e) => PickDrive();
        bar.Controls.Add(btnUp);
        bar.Controls.Add(btnScan);
        bar.Controls.Add(btnOpen);
        bar.Controls.Add(btnDrive);

        _path.Width = 520;
        _path.Margin = new Padding(8, 4, 0, 0);
        _path.Text = startPath ?? "C:\\";
        _path.KeyDown += (s, e) =>
        {
            if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; _ = ScanAsync(_path.Text); }
        };
        bar.Controls.Add(_path);
        root.Controls.Add(bar, 0, 0);

        // 上下分：上面是 Treemap（面积直觉），下面是明细列表（要看路径和精确大小时用）
        var split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Horizontal,
            SplitterDistance = 380,
            FixedPanel = FixedPanel.Panel1,
            BackColor = Theme.Bg
        };

        _map.Dock = DockStyle.Fill;
        _map.BackColor = Color.White;
        _map.DoubleBuffered(true);
        _map.Paint += Map_Paint;
        _map.MouseMove += Map_MouseMove;
        _map.MouseLeave += (s, e) => { if (_hover != null) { _hover = null; _map.Invalidate(); } };
        _map.MouseClick += Map_MouseClick;
        _map.Resize += (s, e) => BuildRects();
        split.Panel1.Controls.Add(_map);

        Theme.StyleListView(_list);
        _list.Dock = DockStyle.Fill;
        _list.Columns.Add("名称", 260);
        _list.Columns.Add("大小", 90);
        _list.Columns.Add("占比", 70);
        _list.Columns.Add("类型", 70);
        _list.Columns.Add("路径 / 说明", 560);
        _list.DoubleClick += (s, e) => Drill(ListUi.Focused(_list)?.Tag as SizeNode);
        _list.SelectedIndexChanged += (s, e) =>
        {
            var n = ListUi.Focused(_list)?.Tag as SizeNode;
            if (n != null) { _hover = n; _map.Invalidate(); }
        };
        _list.ContextMenuStrip = ListUi.Build(
            new ListUi.MenuItem
            {
                Text = "进入这个文件夹", Bold = true,
                Action = lv => Drill(ListUi.Focused(lv)?.Tag as SizeNode),
                EnabledWhen = lv => (ListUi.Focused(lv)?.Tag as SizeNode)?.IsDir == true
            },
            new ListUi.MenuItem
            {
                Text = "在资源管理器中显示",
                Action = lv => ListUi.OpenLocation((ListUi.Focused(lv)?.Tag as SizeNode)?.FullPath),
                EnabledWhen = lv => ListUi.Focused(lv) != null
            },
            new ListUi.MenuItem
            {
                Text = "排除此项（永不清理 / 永不迁移）",
                Action = lv => { var n = ListUi.Focused(lv)?.Tag as SizeNode; if (n != null) { ExcludeDialog.QuickAdd(this, new[] { n.FullPath }, "这一项"); _ = ScanAsync(_path.Text); } },
                EnabledWhen = lv => !string.IsNullOrEmpty((ListUi.Focused(lv)?.Tag as SizeNode)?.FullPath)
            });
        split.Panel2.Controls.Add(_list);

        root.Controls.Add(split, 0, 1);

        _phase.AutoSize = true;
        _phase.Font = Theme.Small;
        _phase.ForeColor = Theme.SubText;
        _phase.Margin = new Padding(2, 12, 0, 0);
        root.Controls.Add(_phase, 0, 2);

        Controls.Add(root);
        // 布局完成后分割条位置才生效：Dock 赋值过程中 SplitterDistance 会被夹到很小的值
        void FixSplit()
        {
            try
            {
                var want = Math.Max(140, (int)(split.Height * 0.55));
                if (split.Height > want + 150 && split.SplitterDistance != want) split.SplitterDistance = want;
            }
            catch { }
        }
        root.Layout += (s, e) => FixSplit();
        Shown += (s, e) => { FixSplit(); BuildRects(); };
        _ = ScanAsync(_path.Text);
    }

    private void Map_Paint(object sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (_rects.Count == 0)
        {
            using var br = new SolidBrush(Theme.SubText);
            g.DrawString(_busy ? "正在统计…" : "没有可显示的内容", Font, br, new PointF(16, 16));
            return;
        }
        for (int i = 0; i < _rects.Count; i++)
        {
            var (rect, node) = _rects[i];
            if (rect.Width < 2 || rect.Height < 2) continue;
            var baseColor = node.Excluded ? Color.FromArgb(150, 150, 150)
                : node.Name.StartsWith("其它（") ? Color.FromArgb(180, 186, 196)
                : Palette[i % Palette.Length];
            if (_hover != null && ReferenceEquals(_hover, node)) baseColor = ControlPaint.Light(baseColor, 0.35f);

            using (var fill = new SolidBrush(baseColor))
                g.FillRectangle(fill, rect);
            using (var pen = new Pen(Color.White, 1.4f))
                g.DrawRectangle(pen, rect.X, rect.Y, Math.Max(0, rect.Width - 1), Math.Max(0, rect.Height - 1));

            // 色块够大才写字，小块写字只会变成乱码
            if (rect.Width > 72 && rect.Height > 34)
            {
                var text = node.Name;
                var sizeText = node.SizeText + " · " + node.PercentText;
                using var font = new Font(Font.FontFamily, 8.5f, FontStyle.Bold);
                using var br = new SolidBrush(Color.White);
                var nameRect = new RectangleF(rect.X + 5, rect.Y + 4, rect.Width - 8, font.Height + 2);
                TextRenderer.DrawText(g, text, font, Rectangle.Round(nameRect), Color.White,
                    TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
                if (rect.Height > 54)
                {
                    using var small = new Font(Font.FontFamily, 8f);
                    var sizeRect = new RectangleF(rect.X + 5, rect.Y + 5 + font.Height, rect.Width - 8, small.Height + 2);
                    TextRenderer.DrawText(g, sizeText, small, Rectangle.Round(sizeRect), Color.White,
                        TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
                }
            }
        }
    }

    private void Map_MouseMove(object sender, MouseEventArgs e)
    {
        var hit = HitTest(e.Location);
        if (!ReferenceEquals(hit, _hover))
        {
            _hover = hit;
            _map.Invalidate();
            _map.Cursor = hit != null && hit.IsDir ? Cursors.Hand : Cursors.Default;
            if (hit != null) _phase.Text = $"{hit.Name}　{hit.SizeText}　{hit.PercentText}" + (hit.IsDir ? "　（点击进入）" : "");
        }
    }

    private void Map_MouseClick(object sender, MouseEventArgs e)
    {
        var hit = HitTest(e.Location);
        if (hit == null) return;
        if (hit.IsDir) Drill(hit);
        else
        {
            foreach (ListViewItem li in _list.Items)
                if (ReferenceEquals(li.Tag, hit)) { li.Selected = true; li.EnsureVisible(); break; }
        }
    }

    private SizeNode HitTest(Point p)
    {
        for (int i = _rects.Count - 1; i >= 0; i--)
            if (_rects[i].rect.Contains(p)) return _rects[i].node;
        return null;
    }

    private void Drill(SizeNode node)
    {
        if (node == null || !node.IsDir || string.IsNullOrEmpty(node.FullPath)) return;
        _history.Push(_path.Text);
        _ = ScanAsync(node.FullPath);
    }

    private void GoUp()
    {
        var cur = PathUtil.Norm(_path.Text);
        var parent = Path.GetDirectoryName(cur.TrimEnd('\\'));
        if (string.IsNullOrEmpty(parent)) { Say("已经在分区根目录"); return; }
        if (_history.Count > 0 && PathUtil.Norm(_history.Peek()) == parent) _history.Pop();
        _ = ScanAsync(parent);
    }

    private void PickDrive()
    {
        var drives = DirSizeMap.Drives();
        if (drives.Count == 0) { Say("没有可用的固定磁盘"); return; }
        using var menu = new ContextMenuStrip();
        foreach (var d in drives)
        {
            var mi = new ToolStripMenuItem(d);
            mi.Click += (s, e) => _ = ScanAsync(d);
            menu.Items.Add(mi);
        }
        menu.Show(Cursor.Position);
    }

    private void Say(string text) => _phase.Text = text;

    private async Task ScanAsync(string dir)
    {
        if (_busy) { Say("上一次统计还没结束，稍等一下"); return; }
        var target = PathUtil.Norm(dir);
        if (string.IsNullOrEmpty(target) || !Directory.Exists(target))
        {
            Say("目录不存在：" + dir);
            return;
        }

        _busy = true;
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        _path.Text = target;
        Say("正在统计 " + target + " …");
        try
        {
            var progress = new Progress<string>(s => { if (Visible) Say(target + "：" + s); });
            var nodes = await DirSizeMap.ScanAsync(target, _cts.Token, progress);
            _nodes.Clear();
            _nodes.AddRange(nodes);

            _list.BeginUpdate();
            _list.Items.Clear();
            foreach (var n in _nodes)
            {
                var li = new ListViewItem(n.Name);
                li.SubItems.Add(n.SizeText);
                li.SubItems.Add(n.PercentText);
                li.SubItems.Add(n.IsDir ? "文件夹" : "文件");
                li.SubItems.Add(n.Excluded ? n.FullPath + "（已排除）" : n.FullPath);
                li.Tag = n;
                if (n.Excluded) li.ForeColor = Theme.SubText;
                _list.Items.Add(li);
            }
            _list.EndUpdate();

            BuildRects();
            long total = _nodes.Sum(n => n.Size);
            Say($"{target}　共 {Fmt.Size(total)}，{_nodes.Count} 个直接子项（点色块可下钻）");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Error("空间分析失败", ex);
            Say("统计失败：" + ex.Message);
        }
        finally { _busy = false; }
    }

    /// <summary>按当前节点算色块位置（窗口大小变化、数据刷新时都要重算）。</summary>
    private void BuildRects()
    {
        _rects.Clear();
        var area = new RectangleF(2, 2, Math.Max(10, _map.ClientSize.Width - 4), Math.Max(10, _map.ClientSize.Height - 4));
        var items = _nodes.Where(n => n.Size > 0).ToList();
        if (items.Count > 0 && area.Width > 4 && area.Height > 4)
            Squarify(items, items.Sum(n => (double)n.Size), area, _rects);
        _map.Invalidate();
    }

    /// <summary>
    /// Squarified Treemap（Bruls 等人的经典算法）：不断把"接下来几个"装进一条，
    /// 只要长宽比还能变好就继续装，装不下就换行。这样色块接近正方形，比条状更容易比较面积。
    /// </summary>
    private static void Squarify(List<SizeNode> items, double totalValue, RectangleF free,
        List<(RectangleF rect, SizeNode node)> output)
    {
        if (totalValue <= 0) return;
        double areaTotal = free.Width * free.Height;
        var areas = items.Select(i => i.Size / totalValue * areaTotal).ToList();

        int idx = 0;
        while (idx < items.Count && free.Width > 0.5 && free.Height > 0.5)
        {
            bool column = free.Width >= free.Height;      // 沿较短边铺一条
            double side = column ? free.Height : free.Width;
            int count = 1;
            double rowSum = areas[idx];
            double best = WorstRatio(areas, idx, count, side, rowSum);
            while (idx + count < areas.Count)
            {
                double nextSum = rowSum + areas[idx + count];
                double ratio = WorstRatio(areas, idx, count + 1, side, nextSum);
                if (ratio > best) break;
                rowSum = nextSum; best = ratio; count++;
            }

            double thickness = rowSum / side;
            double offset = 0;
            for (int k = 0; k < count; k++)
            {
                double len = areas[idx + k] / thickness;
                RectangleF r = column
                    ? new RectangleF(free.X, free.Y + (float)offset, (float)thickness, (float)len)
                    : new RectangleF(free.X + (float)offset, free.Y, (float)len, (float)thickness);
                output.Add((r, items[idx + k]));
                offset += len;
            }

            if (column) free = new RectangleF(free.X + (float)thickness, free.Y, free.Width - (float)thickness, free.Height);
            else free = new RectangleF(free.X, free.Y + (float)thickness, free.Width, free.Height - (float)thickness);
            idx += count;
        }

        // 浮点误差可能剩下最后一项：给它剩下的整块，别让它凭空消失
        if (idx == items.Count - 1 && free.Width > 0 && free.Height > 0)
            output.Add((free, items[idx]));
    }

    private static double WorstRatio(List<double> areas, int start, int count, double side, double sum)
    {
        if (sum <= 0) return double.MaxValue;
        double thickness = sum / side;
        double worst = 0;
        for (int i = start; i < start + count; i++)
        {
            double len = areas[i] / thickness;
            double ratio = Math.Max(thickness / len, len / thickness);
            if (ratio > worst) worst = ratio;
        }
        return worst;
    }

    private static void OpenDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "\"" + dir + "\"") { UseShellExecute = true });
        }
        catch { }
    }
}

internal static class ControlDoubleBuffer
{
    /// <summary>WinForms 的 DoubleBuffered 是 protected，扩展方法里用反射打开，避免自绘闪烁。</summary>
    public static void DoubleBuffered(this Control c, bool on)
    {
        try
        {
            var pi = typeof(Control).GetProperty("DoubleBuffered",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            pi?.SetValue(c, on);
        }
        catch { }
    }
}
