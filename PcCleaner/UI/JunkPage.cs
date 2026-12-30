using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using PcCleaner.Clean;
using PcCleaner.Core;

namespace PcCleaner.UI;

/// <summary>【垃圾清理】页：扫描 → 分类勾选 → 二次确认 → 清理（实时显示文件明细）→ 刷新磁盘。</summary>
public sealed class JunkPage : UserControl
{
    private readonly MainForm _host;
    private readonly ListView _list = new();
    private readonly Button _btnScan;
    private readonly Button _btnClean;
    private readonly Button _btnToggle;
    private readonly ProgressBar _bar = new();
    private readonly Label _summary = new();
    private readonly LinkLabel _howLink;
    private readonly Label _phase = new();
    private readonly Label _currentFile = new();
    private readonly ImageList _checkImages = new();
    private readonly JunkScanner _scanner = new();
    private readonly JunkCleaner _cleaner = new();

    /// <summary>「只提示、不可勾」的行在分类名前的文字标识（顶替被隐藏的复选框）。</summary>
    public const string ReportOnlyMarker = "☐ 不可勾";

    /// <summary>某一分类是否可以被勾选清理（「仅提示」类永远不行）。</summary>
    public static bool Checkable(JunkCategoryResult r) => r != null && !r.Category.ReportOnly;

    // 给冒烟测试用的状态图取样（验证 0 号空白、1/2 号真的画了框）
    public static Bitmap BlankBoxImageForTest() => BlankBoxImage();
    public static Bitmap CheckBoxImageForTest(bool ticked) => CheckBoxImage(ticked);

    private CancellationTokenSource _cts;
    private bool _busy;
    private List<JunkCategoryResult> _results = new();

    public JunkPage(MainForm host)
    {
        _host = host;
        BackColor = Theme.Bg;

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, BackColor = Theme.Bg };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 48f));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 22f));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 30f));

        // 标题区
        var head = new Panel { Dock = DockStyle.Fill, Height = 78, BackColor = Theme.Bg, Padding = new Padding(0, 0, 0, 6) };
        var title = Theme.Label("垃圾清理", false, Theme.Text112);
        title.Location = new Point(0, 0);
        var desc = Theme.Label("只清理系统临时文件、浏览器缓存、更新缓存、错误报告等安全目录；被占用或无权限的文件自动跳过并写入日志。", true);
        desc.Location = new Point(0, 28);
        _summary.Text = "尚未扫描";
        _summary.AutoSize = true;
        _summary.Font = Theme.Bold9;
        _summary.ForeColor = Theme.Primary;
        _summary.Location = new Point(0, 50);

        // 「仅提示」类出现时才显示的「怎么清？」链接（点开告诉你系统自带的释放方式）
        _howLink = new LinkLabel
        {
            Text = "怎么清？",
            AutoSize = true,
            Font = Theme.Bold9,
            LinkColor = Theme.Primary,
            ActiveLinkColor = Theme.PrimaryHover,
            VisitedLinkColor = Theme.Primary,
            LinkBehavior = LinkBehavior.HoverUnderline,
            Location = new Point(0, 50),
            Visible = false,
            Cursor = Cursors.Hand
        };
        _howLink.LinkClicked += (s, e) => ShowUpgradeHint();

        head.Controls.Add(title);
        head.Controls.Add(desc);
        head.Controls.Add(_summary);
        head.Controls.Add(_howLink);
        root.Controls.Add(head, 0, 0);

        // 工具条
        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Fill, BackColor = Theme.Bg, Padding = new Padding(0, 4, 0, 0), WrapContents = false };
        _btnScan = Theme.PrimaryButton("扫描垃圾");
        _btnScan.Click += async (s, e) => await ScanAsync();
        _btnClean = Theme.GhostButton("清理选中");
        _btnClean.Click += BtnClean_Click;
        _btnToggle = Theme.GhostButton("全不选", 82);
        _btnToggle.Click += (s, e) => ToggleAll();
        _bar.Width = 220;
        _bar.Height = 18;
        _bar.Style = ProgressBarStyle.Blocks;
        _bar.Margin = new Padding(6, 8, 8, 0);
        _phase.AutoSize = true;
        _phase.Font = Theme.Small;
        _phase.ForeColor = Theme.SubText;
        _phase.Margin = new Padding(0, 10, 0, 0);
        _phase.Text = "点【扫描垃圾】开始 · 右键条目可打开所在文件夹";

        toolbar.Controls.Add(_btnScan);
        toolbar.Controls.Add(_btnClean);
        toolbar.Controls.Add(_btnToggle);
        toolbar.Controls.Add(_bar);
        toolbar.Controls.Add(_phase);
        root.Controls.Add(toolbar, 0, 1);

        // 列表
        Theme.StyleListView(_list);
        _list.CheckBoxes = true;
        _list.MultiSelect = true;
        _list.Dock = DockStyle.Fill;
        _list.ShowItemToolTips = true;
        _list.Columns.Add("分类", 230);
        _list.Columns.Add("占用大小", 100);
        _list.Columns.Add("说明 / 风险提示", 320);
        _list.Columns.Add("路径", 400);
        // 自绘状态图：只有给 ListView 挂上 StateImageList，才能把某一行的复选框彻底隐藏（设为 0 号图），
        // 「仅提示」类就是这样处理的；普通行仍按 Windows 的勾选行为在 1/2 号图之间切换。
        _checkImages.ImageSize = new Size(16, 16);
        _checkImages.ColorDepth = ColorDepth.Depth32Bit;
        _checkImages.Images.Add(BlankBoxImage());      // 0 号：空白（用来隐藏复选框）
        _checkImages.Images.Add(CheckBoxImage(false)); // 1 号：未勾
        _checkImages.Images.Add(CheckBoxImage(true));  // 2 号：已勾
        _list.StateImageList = _checkImages;
        _list.ItemChecked += (s, e) =>
        {
            // 复选框被程序或窗口消息改动后，把「仅提示」行的框重新压回不可见
            if (e.Item?.Tag is JunkCategoryResult ro && ro.Category.ReportOnly) e.Item.StateImageIndex = 0;
            UpdateSummary();
        };
        _list.ItemCheck += List_ItemCheck;
        _list.MouseDown += (s, e) => ListUi.SelectUnderCursor(_list, e);
        _list.MouseClick += List_MouseClick;
        _list.ContextMenuStrip = BuildMenu();
        root.Controls.Add(_list, 0, 2);

        // 正在清理的文件（单独一行，够宽，不会被状态栏挤掉）
        _currentFile.Dock = DockStyle.Fill;
        _currentFile.Font = Theme.Small;
        _currentFile.ForeColor = Theme.SubText;
        _currentFile.Text = "";
        _currentFile.AutoEllipsis = true;
        root.Controls.Add(_currentFile, 0, 3);

        var foot = Theme.Label("提示：清理浏览器缓存会退出部分网站的登录状态；微信/QQ 缓存默认不勾选，请自行确认。", true);
        foot.Dock = DockStyle.Fill;
        root.Controls.Add(foot, 0, 4);

        Controls.Add(root);
    }

    /// <summary>0 号状态图：完全透明，用来让某一行的复选框「不存在」。</summary>
    private static Bitmap BlankBoxImage()
    {
        var bmp = new Bitmap(16, 16);
        return bmp;   // 32bpp ARGB 默认全透明
    }

    /// <summary>1/2 号状态图：仿系统复选框（透明底 + 1px 留边 + 14px 方框，尽量占满 16px 位，避免看起来「缺一块」）。</summary>
    private static Bitmap CheckBoxImage(bool ticked)
    {
        var bmp = new Bitmap(16, 16);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);
        var box = new Rectangle(1, 1, 14, 14);
        if (ticked)
        {
            using var fill = new SolidBrush(Theme.Primary);
            using var pen = new Pen(Theme.Primary);
            g.FillRectangle(fill, box);
            g.DrawRectangle(pen, box.X, box.Y, box.Width - 1, box.Height - 1);
            using var tick = new Pen(Color.White, 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLines(tick, new[] { new PointF(4.2f, 8.4f), new PointF(6.9f, 11.2f), new PointF(11.9f, 4.8f) });
        }
        else
        {
            using var pen = new Pen(Theme.SubText);
            g.DrawRectangle(pen, box.X, box.Y, box.Width - 1, box.Height - 1);
        }
        return bmp;
    }

    /// <summary>把「仅提示」行的复选框彻底隐藏（状态图 0），并保证勾选状态是干净的。</summary>
    private void HideReportOnlyBoxes()
    {
        foreach (ListViewItem it in _list.Items)
        {
            if (it.Tag is JunkCategoryResult r && r.Category.ReportOnly)
            {
                if (it.Checked) it.Checked = false;
                it.StateImageIndex = 0;   // 0 = 不画状态图 → 复选框消失，文字左移到框位，由「☐ 不可勾」顶替
            }
            else
            {
                it.StateImageIndex = it.Checked ? 2 : 1;
            }
        }
    }

    /// <summary>点「仅提示」行左侧原本放复选框的那条窄带时给出说明（点其它位置只是选中行，不打扰）。</summary>
    private void List_MouseClick(object sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        var hit = _list.HitTest(e.Location);
        if (hit.Item?.Tag is not JunkCategoryResult r || !r.Category.ReportOnly) return;
        try
        {
            var rc = hit.Item.GetBounds(ItemBoundsPortion.Entire);
            if (e.X - rc.Left > 22) return;   // 只认框位附近，避免正常查看条目时被打扰
        }
        catch { return; }
        ExplainReportOnly(r.Category.Name);
    }

    /// <summary>用户点到「仅提示」类的框位（那里已经没有框）时的说明，不改任何状态。</summary>
    private void ExplainReportOnly(string name)
    {
        var msg = $"「{name}」只统计占空间大小，本程序不删除它（属主多是 TrustedInstaller，强删会破坏系统或让升级无法回滚）。释放请用系统自带方式：cleanmgr 勾「以前的 Windows 安装」，或「设置 → 存储 → 临时文件」。";
        _host.SetStatus(msg);
        _phase.Text = "该类只提示不可勾：释放请用 cleanmgr「以前的 Windows 安装」";
        _howLink.Visible = true;
        UpdateSummary();
        Log.Info("[垃圾清理] 点到了仅提示分类：" + name);
    }

    /// <summary>「怎么清？」的说明窗：给出系统自带的释放路径，并可一键跳到「存储」设置页。</summary>
    private void ShowUpgradeHint()
    {
        var size = _results.Where(r => r.Category.ReportOnly && r.Size > 0).Sum(r => r.Size);
        var text =
            "Windows 升级残留（Windows.old / $WINDOWS.~BT 等）是系统升级时留下的备份，本程序只统计、不删除。\n\n" +
            "原因有三：① 属主是 TrustedInstaller，普通删除会被拒绝，强改属主有风险；② 它们是你回滚到旧版本的唯一依据，删掉就退不回去了；" +
            "③ 由系统自己的清理器删除时才会顺带处理服务、驱动包、$WinREAgent 等关联项，第三方程序只删目录容易留下半残状态。\n\n" +
            (size > 0 ? $"当前这类共占 {Fmt.Size(size)}。\n\n" : "\n") +
            "两种官方释放方式（需要管理员权限）：\n" +
            "1. 运行 cleanmgr → 选 C: → 点「清理系统文件」→ 勾「以前的 Windows 安装」和「临时 Windows 安装文件」→ 确定；\n" +
            "2. 设置 → 系统 → 存储 → 临时文件 → 勾同名两项 → 删除。\n\n" +
            "要现在打开「存储 → 临时文件」页面吗？";
        var r = MessageBox.Show(FindForm(), text, "Windows 升级残留 · 怎么清？",
            MessageBoxButtons.YesNo, MessageBoxIcon.Information, MessageBoxDefaultButton.Button1);
        if (r == DialogResult.Yes) OpenStorageSettings();
    }

    private void OpenStorageSettings()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:storagesense") { UseShellExecute = true });
            _host.SetStatus("已打开「存储」设置页，请点【临时文件】并按提示勾选。");
        }
        catch (Exception ex)
        {
            Log.Error("打开存储设置失败", ex);
            MessageBox.Show(FindForm(), "打不开设置页，请手动：Win+R → 输入 ms-settings:storagesense → 回车。", "提示");
        }
    }

    private ContextMenuStrip BuildMenu()
    {
        return ListUi.Build(
            new ListUi.MenuItem
            {
                Text = "打开所在文件夹",
                Bold = true,
                Action = lv =>
                {
                    var r = SelectedResult(lv);
                    if (r == null) return;
                    if (r.Category.IsRecycleBin) { ListUi.OpenLocation("回收站"); return; }
                    var p = r.Resolved.FirstOrDefault();
                    if (string.IsNullOrEmpty(p))
                    {
                        MessageBox.Show(this, "该分类没有可打开的本地目录（可能已被清空）。", "提示");
                        return;
                    }
                    ListUi.OpenLocation(p);
                },
                EnabledWhen = lv => SelectedResult(lv) != null
            },
            new ListUi.MenuItem
            {
                Text = "清理选中项",
                Bold = true,
                Action = lv => BtnClean_Click(lv, EventArgs.Empty),
                EnabledWhen = lv => !_busy && CheckedResults(lv).Any()
            },
            new ListUi.MenuItem { Text = "查看全部路径", SeparatorBefore = true, Action = lv => ShowPaths(lv), EnabledWhen = lv => SelectedResult(lv) != null },
            new ListUi.MenuItem
            {
                Text = "复制路径",
                Action = lv =>
                {
                    var r = SelectedResult(lv);
                    if (r == null) return;
                    try { Clipboard.SetText(string.Join(Environment.NewLine, r.Resolved)); } catch { }
                },
                EnabledWhen = lv => SelectedResult(lv) != null
            },
            new ListUi.MenuItem
            {
                Text = "勾选此项",
                SeparatorBefore = true,
                Action = lv =>
                {
                    var it = ListUi.Focused(lv);
                    if (it == null) return;
                    if (it.Tag is JunkCategoryResult r && r.Category.ReportOnly) { ExplainReportOnly(r.Category.Name); return; }
                    it.Checked = true;
                },
                EnabledWhen = lv => ListUi.Focused(lv) != null
            },
            new ListUi.MenuItem
            {
                Text = "取消勾选",
                Action = lv => { var it = ListUi.Focused(lv); if (it != null) it.Checked = false; },
                EnabledWhen = lv => ListUi.Focused(lv) != null
            },
            new ListUi.MenuItem { Text = "全选", Action = lv => SetAllChecked(true), EnabledWhen = lv => lv.Items.Count > 0 },
            new ListUi.MenuItem { Text = "全不选", Action = lv => SetAllChecked(false), EnabledWhen = lv => lv.Items.Count > 0 });
    }

    private static JunkCategoryResult SelectedResult(ListView lv)
    {
        var item = ListUi.Focused(lv);
        return item?.Tag as JunkCategoryResult;
    }

    private static List<JunkCategoryResult> CheckedResults(ListView lv)
        => lv.CheckedItems.Cast<ListViewItem>()
             .Select(i => i.Tag as JunkCategoryResult)
             .Where(r => r != null && r.Size > 0)
             .ToList();

    private void ShowPaths(ListView lv)
    {
        var r = SelectedResult(lv);
        if (r == null) return;
        var rows = r.Resolved.Select(p => (p, Directory.Exists(p) ? "目录存在" : File.Exists(p) ? "文件存在" : "已不存在")).ToList();
        if (rows.Count == 0) rows.Add(("（无）", "该分类当前没有可清理路径"));
        ResultDialog.Show(FindForm(), r.Category.Name + " · 路径明细",
            $"分类：{r.Category.Name}\n占用：{Fmt.Size(r.Size)}（{r.FileCount} 个文件）\n说明：{r.Category.Note}",
            rows, "路径", "状态");
    }

    public async Task ScanAsync()
    {
        if (_busy) return;
        var job = _host.BeginJob("垃圾扫描");
        if (job == null) return;
        _busy = true;
        SetBusyUi(true);
        _cts = CancellationTokenSource.CreateLinkedTokenSource(job.Cts.Token);
        _list.Items.Clear();
        _results.Clear();
        _bar.Style = ProgressBarStyle.Marquee;
        _summary.Text = "正在扫描…";
        _phase.Text = "准备扫描…";
        _currentFile.Text = "";

        var progress = new Progress<string>(s => { _phase.Text = s; _host.SetStatus(s); });
        try
        {
            var results = await _scanner.ScanAsync(progress, _cts.Token);
            _results = results;
            Populate();
            _host.SetStatus("扫描完成，共 " + results.Count + " 个分类");
            Log.Info("[扫描] 完成，共 " + results.Count + " 个分类");
        }
        catch (OperationCanceledException)
        {
            _phase.Text = "已取消";
        }
        catch (Exception ex)
        {
            Log.Error("垃圾扫描失败", ex);
            _phase.Text = "扫描失败";
            MessageBox.Show(this, "扫描失败：" + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _bar.Style = ProgressBarStyle.Blocks;
            _bar.Value = 0;
            _busy = false;
            SetBusyUi(false);
            UpdateSummary();
            _host.EndJob(job);
        }
    }

    private void Populate()
    {
        _list.BeginUpdate();
        _list.Items.Clear();
        var checkedIds = _host.Cfg.JunkCheckedIds ?? new List<string>();
        var hasSaved = checkedIds.Count > 0;

        foreach (var r in _results.OrderByDescending(x => x.Size))
        {
            // 「仅提示」类没有复选框，用文字标识顶替（否则那一格空着，用户会以为界面坏了）；
            // 名称里的「（仅提示）」和这个标识重复，显示时去掉，省出宽度给真正的名字。
            var shownName = r.Category.Name.Replace("（仅提示）", "");
            var name = r.Category.ReportOnly ? ReportOnlyMarker + "　" + shownName : shownName;
            var item = new ListViewItem(name);
            item.SubItems.Add(Fmt.Size(r.Size));
            // 有排除名单命中时明确写出来，避免用户以为"怎么只扫出这么点"
            var note = r.Category.Note;
            if (r.Excluded != null && r.Excluded.Count > 0)
                note += $"（其中 {r.Excluded.Count} 处已在你的排除名单里，已跳过）";
            item.SubItems.Add(note);
            item.SubItems.Add(r.PathSummary);
            item.Tag = r;
            item.ToolTipText = r.Category.Name + "\n" + r.Category.Note;   // 说明列放不下时，悬停看全文
            // 回收站是不可恢复操作：永不从上次的勾选状态恢复，每次都要用户自己勾
            var isRecycle = r.Category.IsRecycleBin;
            item.Checked = !r.Category.ReportOnly && r.Size > 0 && (isRecycle
                ? false
                : (hasSaved ? checkedIds.Contains(r.Category.Id) : r.Category.DefaultChecked));
            if (r.Size == 0) item.ForeColor = Theme.SubText;
            else if (r.Category.ReportOnly) item.ForeColor = Theme.Careful;   // 琥珀色：看得见、不可勾
            _list.Items.Add(item);
        }
        _list.EndUpdate();
        HideReportOnlyBoxes();
    }

    private void SetAllChecked(bool value)
    {
        foreach (ListViewItem item in _list.Items)
        {
            var r = (JunkCategoryResult)item.Tag;
            if (r.Size > 0 && Checkable(r)) item.Checked = value;
        }
        HideReportOnlyBoxes();
    }

    /// <summary>“仅提示”的分类（如 Windows 升级残留）不允许勾选，防止误以为本程序会删。</summary>
    private void List_ItemCheck(object sender, ItemCheckEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _list.Items.Count) return;
        var item = _list.Items[e.Index];
        if (item.Tag is JunkCategoryResult r && r.Category.ReportOnly)
        {
            // 框已被隐藏（状态图 0），但 Windows 仍会对那格点击做出勾选反应，所以这里照旧拦下并说明；
            // 状态图会在 ItemChecked 里被重新压回 0，框不会「冒」出来。
            if (e.NewValue == CheckState.Checked) e.NewValue = CheckState.Unchecked;
            if (e.CurrentValue != e.NewValue) ExplainReportOnly(r.Category.Name);
        }
    }

    private void ToggleAll()
    {
        if (_list.Items.Count == 0) return;
        bool anyUnchecked = _list.Items.Cast<ListViewItem>().Any(i => !i.Checked && ((JunkCategoryResult)i.Tag).Size > 0);
        SetAllChecked(anyUnchecked);
        _btnToggle.Text = anyUnchecked ? "全不选" : "全选";
    }

    private void UpdateSummary()
    {
        if (_results.Count == 0)
        {
            _summary.Text = "尚未扫描";
            _howLink.Visible = false;
            return;
        }

        long total = _results.Where(r => !r.Category.ReportOnly).Sum(r => r.Size);
        long hint = _results.Where(r => r.Category.ReportOnly).Sum(r => r.Size);
        long selected = _list.CheckedItems.Cast<ListViewItem>()
            .Select(i => (JunkCategoryResult)i.Tag)
            .Where(r => r != null && !r.Category.ReportOnly)
            .Sum(r => r.Size);

        _summary.Text = $"合计可清理 {Fmt.Size(total)}　已勾选 {Fmt.Size(selected)}"
            + (hint > 0 ? $"　另有仅提示 {Fmt.Size(hint)}（不可勾，需用系统磁盘清理）" : "");

        _howLink.Visible = hint > 0;
        if (_howLink.Visible)
        {
            _howLink.Location = new Point(_summary.Right + 8, _summary.Top);
            _howLink.BringToFront();
        }
    }

    private async void BtnClean_Click(object sender, EventArgs e)
    {
        if (_busy) return;

        var selected = CheckedResults(_list);

        if (selected.Count == 0)
        {
            MessageBox.Show(this, "请先扫描，并勾选需要清理的项目。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        long total = selected.Sum(r => r.Size);
        var names = string.Join("、", selected.Select(r => r.Category.Name));
        var recycleWarn = selected.Any(r => r.Category.IsRecycleBin)
            ? "\n\n注意：本次包含【回收站】，会永久清空 C 盘回收站里的全部内容（不经过回收站、无法恢复）。"
            : "";
        var confirm = MessageBox.Show(this,
            $"将清理 {selected.Count} 项，预计释放 {Fmt.Size(total)}：\n\n{names}" + recycleWarn +
            "\n\n正在被占用的文件会跳过，删除后不可恢复。是否继续？",
            "确认清理", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
        if (confirm != DialogResult.OK) return;

        _host.Cfg.JunkCheckedIds = selected.Select(r => r.Category.Id).ToList();
        _host.Cfg.Save();

        var job = _host.BeginJob("垃圾清理");
        if (job == null) return;

        _busy = true;
        SetBusyUi(true);
        _cts = CancellationTokenSource.CreateLinkedTokenSource(job.Cts.Token);
        _bar.Style = ProgressBarStyle.Continuous;
        _bar.Maximum = 100;
        _bar.Value = 0;

        var progress = new Progress<CleanProgress>(p =>
        {
            var file = p.CurrentFile ?? "";
            if (file.Length > 96) file = file.Substring(0, 40) + " … " + file.Substring(file.Length - 48);
            _phase.Text = $"{p.Category}（{p.CategoryIndex}/{p.CategoryCount}）· 已删除 {Fmt.Size(p.DeletedBytes)} · 跳过 {p.SkippedFiles}";
            _currentFile.Text = string.IsNullOrEmpty(file) ? "" : "正在清理：" + file;
            _host.SetStatus($"正在清理 {p.CategoryIndex}/{p.CategoryCount} · {p.Category} · {file}");
            if (total > 0) _bar.Value = (int)Math.Min(100, p.DeletedBytes * 100 / total);
        });

        try
        {
            var summary = await _cleaner.CleanAsync(selected, progress, _cts.Token);

            _host.RefreshDiskInfo();
            _bar.Value = 100;
            _phase.Text = $"清理完成，释放 {Fmt.Size(summary.DeletedBytes)}";
            _currentFile.Text = "";
            _host.SetStatus($"清理完成：释放 {Fmt.Size(summary.DeletedBytes)}，删除 {summary.DeletedFiles} 个文件，跳过 {summary.SkippedFiles} 个");

            var rows = new List<(string key, string value)>();
            rows.Add(("合计释放", Fmt.Size(summary.DeletedBytes)));
            rows.Add(("删除文件", summary.DeletedFiles + " 个"));
            rows.Add(("跳过", $"{summary.SkippedFiles} 个（被占用 {summary.SkippedBusy} / 权限不足 {summary.SkippedDenied}）"));
            if (summary.SkippedDenied > 0)
                rows.Add(("无权限说明", "多为系统服务独占的日志/数据库（属主是 SYSTEM），管理员也删不掉；强行改属主有风险，故跳过"));
            if (summary.RecycleEmptied) rows.Add(("回收站", "已清空，约 " + Fmt.Size(summary.RecycleBytes)));
            rows.Add(("—— 分类明细 ——", ""));
            foreach (var d in summary.Details) rows.Add(SplitDetail(d));
            if (summary.Errors.Count > 0)
            {
                rows.Add(("—— 未删除条目（已写日志）——", ""));
                foreach (var err in summary.Errors.Take(200)) rows.Add(("跳过", err));
            }

            ResultDialog.Show(FindForm(), "清理完成",
                $"释放空间：{Fmt.Size(summary.DeletedBytes)}　删除 {summary.DeletedFiles} 个文件　跳过 {summary.SkippedFiles} 个" +
                (summary.SkippedDenied > 0 ? $"（其中 {summary.SkippedDenied} 个是系统保护文件，管理员也不可删，属正常）" : "") + "\n" +
                "下面是本次清理的明细，可在列表里拖动滚动条查看，或点【复制明细】保存。",
                rows, "项目", "明细");
        }
        catch (OperationCanceledException)
        {
            _phase.Text = "已取消清理";
        }
        catch (Exception ex)
        {
            Log.Error("清理失败", ex);
            MessageBox.Show(this, "清理失败：" + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _busy = false;
            SetBusyUi(false);
            _currentFile.Text = "";
            _host.EndJob(job);
        }

        // 清理属于改动类任务，跑完再自动重新扫描（这时任务已经结束，可以正常拿锁）
        if (!job.CancelRequested) await ScanAsync();
    }

    private static (string key, string value) SplitDetail(string detail)
    {
        int idx = detail.IndexOf('：');
        if (idx <= 0) return (detail, "");
        return (detail[..idx], detail[(idx + 1)..]);
    }

    private void SetBusyUi(bool busy)
    {
        _btnScan.Enabled = !busy;
        _btnClean.Enabled = !busy;
        _btnToggle.Enabled = !busy;
        _list.Enabled = !busy;
    }
}
