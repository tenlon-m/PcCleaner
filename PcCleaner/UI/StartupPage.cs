using System.Windows.Forms;
using PcCleaner.Clean;
using PcCleaner.Core;

namespace PcCleaner.UI;

/// <summary>【启动项】页：Run/RunOnce、启动文件夹、计划任务、第三方服务、登录外壳的启用/禁用/删除。</summary>
public sealed class StartupPage : ToolPageBase
{
    private readonly ListView _list = new();
    private List<StartupItem> _items = new();
    private bool _busy;
    private readonly ComboBox _filter = new();
    /// <summary>true = 只看本工具/系统里"已启用"的，false = 全看。</summary>
    private bool _onlyEnabled;

    private static readonly (string label, StartupSource? source)[] FilterOptions =
    {
        ("全部来源", null),
        ("注册表 Run/RunOnce", StartupSource.Registry),
        ("启动文件夹", StartupSource.StartupFolder),
        ("计划任务", StartupSource.ScheduledTask),
        ("系统服务", StartupSource.Service),
        ("登录外壳", StartupSource.Winlogon)
    };

    public StartupPage(MainForm host) : base(host,
        "开机启动项",
        "五类自启一起看：①注册表 Run/RunOnce ②「启动」文件夹 ③计划任务（开机/登录触发的） ④第三方自动启动服务 ⑤登录外壳 Winlogon。" +
        "每项都标了「功能说明」和「建议」：建议保留 / 看情况 / 可禁用 / 死链可清 / 未收录。禁用不是删除：注册表项与启动文件搬进本工具隔离区，服务只改启动类型并记下原值，随时可以恢复。",
        "提示：登录外壳（Winlogon）属系统关键组件，只展示、不提供禁用；Microsoft 自家服务不列出，避免把第三方服务埋掉。")
    {
        Theme.StyleListView(_list);
        _list.MultiSelect = true;
        _list.Dock = DockStyle.Fill;
        _list.ShowItemToolTips = true;
        _list.Columns.Add("名称", 140);
        _list.Columns.Add("来源", 80);
        _list.Columns.Add("位置", 112);
        _list.Columns.Add("状态", 64);
        _list.Columns.Add("建议", 88);
        _list.Columns.Add("功能说明", 350);
        _list.Columns.Add("命令 / 路径", 200);
        _list.MouseDown += (s, e) => ListUi.SelectUnderCursor(_list, e);
        _list.DoubleClick += (s, e) => ToggleSelected();
        _list.ContextMenuStrip = ListUi.Build(
            new ListUi.MenuItem
            {
                Text = "这是做什么的（查看说明）", Bold = true,
                Action = lv => ShowExplain(FocusedOf(lv)),
                EnabledWhen = lv => FocusedOf(lv) != null
            },
            new ListUi.MenuItem
            {
                Text = "打开所在文件夹",
                Action = lv => { var it = FocusedOf(lv); if (it != null) ListUi.OpenLocation(ExePath(it)); },
                EnabledWhen = lv => FocusedOf(lv) != null
            },
            new ListUi.MenuItem
            {
                Text = "复制命令",
                Action = lv => { var it = FocusedOf(lv); if (it == null) return; try { Clipboard.SetText(it.Command); } catch { } },
                EnabledWhen = lv => FocusedOf(lv) != null
            },
            new ListUi.MenuItem { Text = "启用 / 禁用", SeparatorBefore = true, Bold = true, Action = lv => ToggleSelected(), EnabledWhen = lv => !_busy && lv.SelectedItems.Count > 0 },
            new ListUi.MenuItem { Text = "彻底删除", Action = lv => DeleteSelected(), EnabledWhen = lv => !_busy && lv.SelectedItems.Count > 0 },
            new ListUi.MenuItem { Text = "刷新列表", Action = lv => Refresh_(), EnabledWhen = lv => !_busy });
        Body.Controls.Add(_list);

        AddButton("刷新列表", (s, e) => Refresh_(), primary: true, width: 100);
        AddButton("启用 / 禁用", (s, e) => ToggleSelected(), width: 110);
        AddButton("彻底删除", (s, e) => DeleteSelected(), width: 100, danger: true);
        AddButton("这是做什么的", (s, e) => ShowExplain(FocusedOf(_list)), width: 120);
        AddButton("打开所在文件夹", (s, e) =>
        {
            var it = FocusedOf(_list);
            if (it != null) ListUi.OpenLocation(ExePath(it));
        }, width: 130);

        // 来源筛选：五类混在一起看会很长，默认全看，需要时切到某一类
        var lblFilter = Theme.Label("来源", false, Theme.Text9);
        lblFilter.Margin = new Padding(14, 8, 4, 0);
        Toolbar.Controls.Add(lblFilter);
        _filter.DropDownStyle = ComboBoxStyle.DropDownList;
        _filter.Width = 150;
        _filter.Margin = new Padding(0, 5, 8, 0);
        _filter.Font = Theme.Text9;
        foreach (var (label, _) in FilterOptions) _filter.Items.Add(label);
        _filter.SelectedIndex = 0;
        _filter.SelectedIndexChanged += (s, e) => RenderItems();
        Toolbar.Controls.Add(_filter);

        var chkOnly = new CheckBox { Text = "只看已启用", AutoSize = true, Font = Theme.Text9, Margin = new Padding(0, 8, 0, 0) };
        chkOnly.CheckedChanged += (s, e) => { _onlyEnabled = chkOnly.Checked; RenderItems(); };
        Toolbar.Controls.Add(chkOnly);

        Refresh_();
    }

    private static StartupItem FocusedOf(ListView lv) => ListUi.Focused(lv)?.Tag as StartupItem;

    private static string ExePath(StartupItem it) => StartupItems.TargetExe(it);

    /// <summary>弹窗把这一项讲清楚：做什么的、建议怎么处理、命令是什么、路径在哪。</summary>
    private void ShowExplain(StartupItem it)
    {
        if (it == null) { Say("先在列表里选一项，再点「这是做什么的」。"); return; }
        var text =
            $"{it.Name}\n\n" +
            $"作用：{StripNamePrefix(it)}\n" +
            $"建议：{it.AdviceText} —— {StartupHints.AdviseReason(it.Advice)}\n" +
            $"来源：{it.SourceText} · {it.Location} · {it.StatusText}\n" +
            $"命令 / 路径：{it.Command}\n" +
            $"实际程序：{(string.IsNullOrEmpty(ExePath(it)) ? "（解析不到）" : ExePath(it))}";
        MessageBox.Show(FindForm(), text, "这个启动项是做什么的", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    /// <summary>说明里常以「程序名：」开头，弹窗标题已有名字，去掉重复前缀。</summary>
    private static string StripNamePrefix(StartupItem it)
    {
        var d = it.Description ?? "";
        foreach (var sep in new[] { "：", ":" })
        {
            var head = it.Name + sep;
            if (d.StartsWith(head, StringComparison.OrdinalIgnoreCase)) return d.Substring(head.Length).TrimStart();
        }
        return d;
    }

    private bool _refreshing;

    /// <summary>切到本页时刷新。读注册表 + 启动文件夹放到后台线程，
    /// 否则磁盘忙（比如正在瘦身扫描）时切页面会像卡住一样。</summary>
    public async void Refresh_()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            Say("正在读取启动项…");
            _items = await Task.Run(() => StartupItems.ScanWithHints(CancellationToken.None));
            RenderItems();
            // 后台读完了但用户已经切到别的页（比如启动就直接进「设置」）：别把本页的统计写进状态栏，
            // 否则设置页上会挂着「共 8 项（已启用 8，已禁用 0）」这种看着像状态没更新的文案
            if (Visible) Say(BuildSummary());
        }
        catch (Exception ex)
        {
            Log.Error("读取启动项失败", ex);
            if (Visible) Say("读取启动项失败：" + ex.Message, true);
        }
        finally { _refreshing = false; }
    }

    private string BuildSummary()
    {
        var parts = new List<string> { $"共 {_items.Count} 项（已启用 {_items.Count(i => i.Enabled)}，已禁用 {_items.Count(i => !i.Enabled)}）" };
        foreach (var (label, source) in FilterOptions.Skip(1))
        {
            if (source == null) continue;
            int n = _items.Count(i => i.Source == source);
            if (n > 0) parts.Add($"{label} {n}");
        }
        return string.Join("，", parts);
    }

    /// <summary>按当前筛选条件把 _items 画进列表（来源下拉 + 只看已启用）。</summary>
    private void RenderItems()
    {
        var source = FilterOptions[Math.Max(0, Math.Min(_filter.SelectedIndex, FilterOptions.Length - 1))].source;
        var view = _items.Where(i => source == null || i.Source == source)
                         .Where(i => !_onlyEnabled || i.Enabled)
                         .ToList();

        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var it in view)
        {
            var li = new ListViewItem(it.Name);
            li.SubItems.Add(it.SourceText);
            li.SubItems.Add(it.Location);
            li.SubItems.Add(it.StatusText);
            li.SubItems.Add(it.AdviceText);
            li.SubItems.Add(it.Description);
            li.SubItems.Add(it.Command);
            li.Tag = it;
            li.ToolTipText = $"{it.Name}\n来源：{it.SourceText} · {it.Location}\n作用：{it.Description}\n" +
                             $"建议：{it.AdviceText}（{StartupHints.AdviseReason(it.Advice)}）\n命令：{it.Command}";
            // ListView 默认「整行同色」：不给 UseItemStyleForSubItems=false，给某个 SubItem 上色会被直接忽略（v1.5.9 修的）
            li.UseItemStyleForSubItems = false;
            if (!it.Enabled)
            {
                li.ForeColor = Theme.SubText;
                foreach (ListViewItem.ListViewSubItem sub in li.SubItems) sub.ForeColor = Theme.SubText;
            }
            var adviceCell = li.SubItems[4];
            adviceCell.ForeColor = it.Protected ? Theme.Careful
                : it.Advice switch
                {
                    StartupAdvice.Keep => Theme.Ok,          // 绿：建议保留
                    StartupAdvice.Unknown => Theme.Danger,   // 红：未收录，先看路径
                    StartupAdvice.Broken => Theme.SubText,   // 灰：死链可清
                    StartupAdvice.Careful => Theme.Careful,  // 橙：看情况
                    _ => Theme.Text                          // 可禁用：正常字色
                };
            adviceCell.Font = new Font(li.Font, FontStyle.Bold);
            _list.Items.Add(li);
        }
        _list.EndUpdate();
    }

    private void ToggleSelected()
    {
        if (_busy) return;
        var items = _list.SelectedItems.Cast<ListViewItem>().Select(i => i.Tag as StartupItem).Where(i => i != null).ToList();
        if (items.Count == 0) return;

        // 系统关键组件（登录外壳 Winlogon 等）一律不动：与其让下面的调用失败，不如先讲清楚
        items = DropProtected(items);
        if (items.Count == 0) return;

        // 防误禁：要禁用的项里有「建议保留」的，先把它们是干什么的摊开问一遍
        var toDisable = items.Where(i => i.Enabled).ToList();
        var keep = toDisable.Where(i => i.Advice == StartupAdvice.Keep).ToList();
        if (keep.Count > 0)
        {
            var body = string.Join("\n\n", keep.Take(6).Select(i =>
                $"· {i.Name}｜建议保留\n  作用：{i.Description}\n  原因：{StartupHints.AdviseReason(i.Advice)}"));
            if (keep.Count > 6) body += $"\n\n… 还有 {keep.Count - 6} 项同类";
            var ans = MessageBox.Show(FindForm(),
                $"下面这些项被标为「建议保留」，禁用可能影响系统功能、硬件驱动、安全防护或中文输入：\n\n{body}\n\n仍要禁用吗？",
                "确认禁用建议保留的启动项", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (ans != DialogResult.Yes) return;
        }

        // 未收录的项也提醒一句（不拦，只提示）
        var unknown = toDisable.Where(i => i.Advice == StartupAdvice.Unknown).ToList();
        if (unknown.Count > 0 && keep.Count == 0)
        {
            MessageBox.Show(FindForm(),
                "下面这些项本工具没收录（判断不了用途），禁用前建议右键「这是做什么的」或看「命令 / 路径」：\n\n" +
                string.Join("\n", unknown.Take(8).Select(i => "· " + i.Name + "  →  " + i.Command)),
                "有未收录的启动项", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        _busy = true;
        var errors = new List<string>();
        int changed = 0;
        foreach (var it in items)
        {
            bool ok = it.Enabled ? StartupItems.Disable(it, out var err) : StartupItems.Enable(it, out err);
            if (ok) changed++;
            else if (!string.IsNullOrEmpty(err)) errors.Add(it.Name + "：" + err);
        }
        _busy = false;

        Refresh_();
        Say($"已处理 {changed} 项" + (errors.Count > 0 ? $"，{errors.Count} 项失败" : ""));
        if (errors.Count > 0)
            MessageBox.Show(FindForm(), "以下项目处理失败：\n\n" + string.Join("\n", errors), "部分失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    /// <summary>去掉系统关键组件（并在真的去掉时告诉用户为什么），返回还能处理的那部分。</summary>
    private List<StartupItem> DropProtected(List<StartupItem> items)
    {
        var blocked = items.Where(i => i.Protected).ToList();
        if (blocked.Count == 0) return items;
        MessageBox.Show(FindForm(),
            "下面这些是系统关键组件，本工具只展示、不改动：\n\n" +
            string.Join("\n", blocked.Select(i => $"· {i.Name}（{i.SourceText}）—— {i.ProtectedReason}")) +
            "\n\n它们已从本次操作里排除。",
            "系统关键组件不可改动", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        return items.Where(i => !i.Protected).ToList();
    }

    private void DeleteSelected()
    {
        if (_busy) return;
        var items = _list.SelectedItems.Cast<ListViewItem>().Select(i => i.Tag as StartupItem).Where(i => i != null).ToList();
        if (items.Count == 0) return;

        items = DropProtected(items);
        if (items.Count == 0) return;

        // 服务删注册项属于破坏性操作：这里直接挡掉，只允许禁用
        var svcCount = items.Count(i => i.Source == StartupSource.Service);
        if (svcCount > 0)
        {
            MessageBox.Show(FindForm(),
                $"选中的 {svcCount} 项是系统服务。删服务的注册项属于破坏性操作（卸载软件也可能因此失败），" +
                "本工具只提供「禁用」——需要它时不启动即可。服务项已从本次删除里排除。",
                "服务不提供删除", MessageBoxButtons.OK, MessageBoxIcon.Information);
            items = items.Where(i => i.Source != StartupSource.Service).ToList();
            if (items.Count == 0) return;
        }

        var confirm = MessageBox.Show(FindForm(),
            "彻底删除会移除注册表值或启动文件，无法通过本工具恢复（注册表项会先导出备份）：\n\n" +
            string.Join("\n", items.Take(8).Select(i => "· " + i.Name)) +
            "\n\n是否继续？", "确认删除", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
        if (confirm != DialogResult.OK) return;

        int ok = 0; var errors = new List<string>();
        foreach (var it in items)
        {
            if (StartupItems.Delete(it, out var err)) ok++;
            else errors.Add(it.Name + "：" + err);
        }
        Refresh_();
        Say($"已删除 {ok} 项" + (errors.Count > 0 ? $"，失败 {errors.Count} 项" : ""));
        if (errors.Count > 0)
            MessageBox.Show(FindForm(), "删除失败：\n\n" + string.Join("\n", errors), "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }
}
