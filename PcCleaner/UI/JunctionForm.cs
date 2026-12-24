using System.Windows.Forms;
using PcCleaner.Core;
using PcCleaner.Migrate;

namespace PcCleaner.UI;

/// <summary>
/// 联结管理：查看、校验、删除迁移留下的目录联结。
/// 安全策略：系统内置的兼容性联结（C:\Documents and Settings 这类）只读，界面勾不上、代码层也拒绝删除。
/// </summary>
public sealed class JunctionForm : Form
{
    private readonly TextBox _root = new();
    private readonly ListView _list = new();
    private readonly Label _phase = new();
    private readonly Label _hint = new();
    private readonly ProgressBar _bar = new();
    private readonly Button _btnScan;
    private readonly Button _btnDelete;
    private readonly Button _btnSize;
    private bool _busy;
    private CancellationTokenSource _cts;

    public JunctionForm()
    {
        Text = "目录联结管理";
        ClientSize = new Size(1000, 540);
        MinimumSize = new Size(840, 440);
        StartPosition = FormStartPosition.CenterParent;
        Font = Theme.Text9;
        BackColor = Theme.Bg;

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new Padding(12) };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 44f));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 18f));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 26f));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 30f));

        // 工具栏
        var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        var lbl = Theme.Label("扫描根目录", false, Theme.Text9);
        lbl.Margin = new Padding(0, 8, 6, 0);
        bar.Controls.Add(lbl);
        _root.Width = 230;
        _root.Text = "C:\\";
        _root.Margin = new Padding(0, 4, 8, 0);
        bar.Controls.Add(_root);

        _btnScan = Theme.PrimaryButton("扫描联结", 100, 30);
        _btnScan.Margin = new Padding(0, 2, 8, 0);
        _btnScan.Click += async (s, e) => await ScanAsync();
        bar.Controls.Add(_btnScan);

        _btnDelete = Theme.DangerButton("删除选中联结", 120, 30);
        _btnDelete.Margin = new Padding(0, 2, 8, 0);
        _btnDelete.Enabled = false;
        _btnDelete.Click += (s, e) => DeleteSelected();
        bar.Controls.Add(_btnDelete);

        _btnSize = Theme.GhostButton("计算目标大小", 110);
        _btnSize.Height = 30;
        _btnSize.Margin = new Padding(0, 2, 8, 0);
        _btnSize.Enabled = false;
        _btnSize.Click += async (s, e) => await MeasureSelectedAsync();
        bar.Controls.Add(_btnSize);

        var tip = Theme.Label("删除联结只删链接本身，不动目标盘里的文件", true);
        tip.Margin = new Padding(8, 10, 0, 0);
        bar.Controls.Add(tip);
        root.Controls.Add(bar, 0, 0);

        // 进度条（跑马灯，扫描时可见）
        _bar.Dock = DockStyle.Fill;
        _bar.Style = ProgressBarStyle.Marquee;
        _bar.MarqueeAnimationSpeed = 0;
        _bar.Margin = new Padding(0, 2, 0, 4);
        root.Controls.Add(_bar, 0, 1);

        // 列表
        Theme.StyleListView(_list);
        _list.Dock = DockStyle.Fill;
        _list.FullRowSelect = true;
        _list.Columns.Add("联结位置", 380);
        _list.Columns.Add("指向目标", 320);
        _list.Columns.Add("类别", 110);
        _list.Columns.Add("状态", 130);
        _list.Columns.Add("目标大小", 90);
        _list.SelectedIndexChanged += (s, e) => RefreshButtons();
        _list.DoubleClick += async (s, e) => await MeasureSelectedAsync();
        _list.MouseDown += (s, e) => ListUi.SelectUnderCursor(_list, e);
        _list.ContextMenuStrip = BuildMenu();
        root.Controls.Add(_list, 0, 2);

        _phase.AutoSize = false;
        _phase.Dock = DockStyle.Fill;
        _phase.Font = Theme.Small;
        _phase.ForeColor = Theme.SubText;
        _phase.Text = "选择根目录后点【扫描联结】；扫描过程中会实时显示正在进入的目录";
        _phase.TextAlign = ContentAlignment.MiddleLeft;
        root.Controls.Add(_phase, 0, 3);

        _hint.AutoSize = false;
        _hint.Dock = DockStyle.Fill;
        _hint.Font = Theme.Small;
        _hint.ForeColor = Theme.SubText;
        _hint.TextAlign = ContentAlignment.MiddleLeft;
        root.Controls.Add(_hint, 0, 4);

        Controls.Add(root);
    }

    private ContextMenuStrip BuildMenu()
    {
        return ListUi.Build(
            new ListUi.MenuItem
            {
                Text = "打开联结所在位置",
                Action = lv => { var i = SelectedLink(lv); if (i != null) ListUi.OpenLocation(Path.GetDirectoryName(i.Path)); },
                EnabledWhen = lv => SelectedLink(lv) != null
            },
            new ListUi.MenuItem
            {
                Text = "打开目标位置",
                Action = lv => { var i = SelectedLink(lv); if (i != null) ListUi.OpenLocation(i.Target); },
                EnabledWhen = lv => SelectedLink(lv)?.TargetExists == true
            },
            new ListUi.MenuItem
            {
                Text = "计算目标大小",
                Action = async lv => await MeasureSelectedAsync(),
                EnabledWhen = lv => SelectedLink(lv)?.TargetExists == true
            },
            new ListUi.MenuItem
            {
                Text = "复制联结路径",
                SeparatorBefore = true,
                Action = lv =>
                {
                    var i = SelectedLink(lv);
                    if (i != null) { try { Clipboard.SetText(i.Path); } catch { } }
                },
                EnabledWhen = lv => SelectedLink(lv) != null
            },
            new ListUi.MenuItem
            {
                Text = "删除这个联结",
                Bold = true,
                Action = lv => DeleteSelected(),
                EnabledWhen = lv => SelectedLink(lv)?.CanDelete == true && !_busy
            });
    }

    private static LinkInfo SelectedLink(ListView lv)
    {
        var item = ListUi.Focused(lv) ?? (lv.SelectedItems.Count > 0 ? lv.SelectedItems[0] : null);
        return item?.Tag as LinkInfo;
    }

    private LinkInfo Current => _list.SelectedItems.Count > 0 ? _list.SelectedItems[0].Tag as LinkInfo : null;

    private void RefreshButtons()
    {
        var cur = Current;
        _btnDelete.Enabled = !_busy && cur != null && cur.CanDelete;
        _btnSize.Enabled = !_busy && cur != null && cur.TargetExists;

        if (cur == null) { _hint.Text = ""; return; }
        _hint.Text = cur.Kind switch
        {
            LinkKind.SystemBuiltin => "系统内置联结（只读）：这是 Windows 为兼容旧路径建的别名，删掉会让系统组件或老程序找不到原位置，本程序不允许删除。",
            LinkKind.ProgramCreated => "本程序创建的联结：删除后 C 盘原位置会变回空目录，原程序可能读不到数据。更安全的做法是在【C 盘瘦身】里用【回滚】。",
            _ => cur.TargetExists
                ? "用户自建联结：删除只删链接，目标目录里的文件完整保留。"
                : "目标已丢失的无效联结：删除是安全的（目标不存在的空壳）。"
        };
    }

    private async Task ScanAsync()
    {
        // 扫描中再次点击 = 停止
        if (_busy)
        {
            try { _cts?.Cancel(); } catch { }
            _phase.Text = "正在停止扫描…";
            return;
        }

        var rootDir = _root.Text.Trim();
        if (!Directory.Exists(rootDir))
        {
            MessageBox.Show(this, "目录不存在：" + rootDir, "提示");
            return;
        }

        _busy = true;
        _cts = new CancellationTokenSource();
        _btnScan.Text = "停止扫描";
        _btnDelete.Enabled = false;
        _btnSize.Enabled = false;
        _list.Items.Clear();
        _hint.Text = "";
        _bar.MarqueeAnimationSpeed = 30;
        _phase.Text = "正在扫描…";

        var programLinks = MigrationStore.Load().Records
            .Where(r => r.JunctionCreated && !string.IsNullOrEmpty(r.SourcePath))
            .Select(r => r.SourcePath)
            .ToList();

        var prog = new Progress<LinkScanProgress>(p =>
        {
            _phase.Text = p.Done
                ? $"扫描完成：{p.CurrentDir}"
                : $"正在扫描：{Shorten(p.CurrentDir)}　已扫描 {p.DirsScanned} 个目录　已发现 {p.Found} 个联结";
        });

        try
        {
            var links = await Task.Run(() => LinkInspector.Scan(
                rootDir, 4, _cts.Token, prog,
                info => BeginInvoke(new Action(() => AddRow(info))),
                programLinks));

            _bar.MarqueeAnimationSpeed = 0;
            var sys = links.Count(l => l.Kind == LinkKind.SystemBuiltin);
            var mine = links.Count(l => l.Kind == LinkKind.ProgramCreated);
            var user = links.Count(l => l.Kind == LinkKind.UserCreated);
            var broken = links.Count(l => !l.TargetExists);
            _phase.Text = $"共 {links.Count} 个联结：本程序创建 {mine} / 用户自建 {user} / 系统内置 {sys}（只读），其中目标丢失 {broken} 个";
        }
        catch (OperationCanceledException)
        {
            _bar.MarqueeAnimationSpeed = 0;
            _phase.Text = $"已停止扫描，已发现 {_list.Items.Count} 个联结";
        }
        catch (Exception ex)
        {
            _bar.MarqueeAnimationSpeed = 0;
            Log.Error("扫描联结失败", ex);
            _phase.Text = "扫描失败：" + ex.Message;
        }
        finally
        {
            _busy = false;
            _btnScan.Text = "扫描联结";
            _btnScan.Enabled = true;
            RefreshButtons();
        }
    }

    private static string Shorten(string path)
    {
        const int max = 46;
        if (string.IsNullOrEmpty(path) || path.Length <= max) return path;
        return "…" + path.Substring(path.Length - max);
    }

    private void AddRow(LinkInfo info)
    {
        var li = new ListViewItem(info.Path) { Tag = info };
        li.SubItems.Add(info.Target);
        li.SubItems.Add(info.KindText);
        li.SubItems.Add(info.StatusText);
        li.SubItems.Add(info.SizeText);

        if (info.Kind == LinkKind.SystemBuiltin) li.ForeColor = Theme.SubText;
        else if (!info.TargetExists) li.ForeColor = Theme.Danger;

        _list.Items.Add(li);
    }

    private async Task MeasureSelectedAsync()
    {
        var cur = Current;
        if (cur == null || !cur.TargetExists || _busy) return;
        var item = _list.SelectedItems[0];
        item.SubItems[4].Text = "计算中…";
        try
        {
            var size = await Task.Run(() => PathUtil.GetSize(cur.Target, CancellationToken.None));
            cur.Size = size;
            item.SubItems[4].Text = cur.SizeText;
            _phase.Text = $"目标大小：{cur.Target} = {Fmt.Size(size)}";
        }
        catch (Exception ex)
        {
            item.SubItems[4].Text = "—";
            _phase.Text = "计算失败：" + ex.Message;
        }
    }

    private void DeleteSelected()
    {
        if (_list.SelectedItems.Count == 0) return;
        var item = _list.SelectedItems[0];
        var link = (LinkInfo)item.Tag;

        if (!link.CanDelete)
        {
            MessageBox.Show(this,
                "这是 Windows 自带的兼容性联结（隐藏 + 系统属性），删除后系统组件或老程序会找不到原路径。\n\n本程序不提供删除，只允许查看。",
                "已保护，不可删除", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        string body = link.Kind == LinkKind.ProgramCreated
            ? $"这是本程序迁移时创建的联结：\n\n{link.Path}\n→ {link.Target}\n\n删除后 C 盘原位置会变成空目录，原程序可能读不到数据。\n更安全的做法是在【C 盘瘦身】页用【回滚】恢复原目录。\n\n确定只删除这个联结？"
            : link.TargetExists
                ? $"删除这个用户自建联结？\n\n{link.Path}\n→ {link.Target}\n\n只删除链接本身，目标目录里的文件不会丢失。"
                : $"这是一个无效联结（目标已不存在）：\n\n{link.Path}\n→ {link.Target}\n\n删除它是安全的，确定继续？";

        var r = MessageBox.Show(this, body, "确认删除", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
        if (r != DialogResult.OK) return;

        if (Junction.TryDelete(link.Path, out var error))
        {
            item.Remove();
            _phase.Text = "已删除联结：" + link.Path;
            RefreshButtons();
        }
        else
        {
            MessageBox.Show(this, error ?? "删除失败，可能有程序正在占用该目录。", "失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
