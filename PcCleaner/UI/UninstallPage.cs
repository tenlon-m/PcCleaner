using System.Windows.Forms;
using PcCleaner.Clean;
using PcCleaner.Core;

namespace PcCleaner.UI;

/// <summary>
/// 【程序卸载与残留】页（v1.5.1 起把原来的「卸载残留」页并进来了）：
/// 上面是控制面板里的软件，调它自带的卸载程序；下面既可以扫「某个软件」的残留，
/// 没选中任何软件时点它（按钮此时叫「扫全系统」）就是原来的全系统卸载残留扫描（失效登记项 + 空目录 + 空目录树 + 失效启动项）。
/// </summary>
public sealed class UninstallPage : ToolPageBase
{
    /// <summary>下半区当前是哪种列表（决定删除走哪套逻辑）。</summary>
    private enum ListMode { ProgramLeftovers, SystemResidue }

    private readonly ListView _programs = new();
    private readonly ListView _leftovers = new();
    private readonly TextBox _search = new();
    private readonly Label _leftTitle = new();
    private readonly CheckBox _showSystem = new();
    private readonly CheckBox _scanOtherDrives = new();
    private readonly ToolTip _tips = new();
    private Button _btnScan;         // 「扫选中项 / 扫全系统」：按钮名字跟着有没有选中软件变

    private List<InstalledProgram> _all = new();
    private InstalledProgram _current;              // 当前选中（或刚卸载）的软件
    private List<LeftoverItem> _items = new();      // 单个软件的残留
    private List<ResidueItem> _residue = new();     // 全系统残留
    private ListMode _mode = ListMode.ProgramLeftovers;
    private bool _busy;
    private bool _loaded;
    private bool _residueScanned;
    private string _residueSummary = "";

    public UninstallPage(MainForm host) : base(host,
        "程序卸载",
        "列出「程序和功能」里的软件，点一下就能调用它自带的卸载程序；卸载完自动扫它留下的注册表键和磁盘文件夹，勾选后再删。下面点「扫全系统」（没选中软件时的按钮名）就能独立扫描全系统的卸载残留（注册表里登记了但目录已不存在的软件、启动文件夹里指向不存在程序的失效快捷方式、空文件夹、只剩空目录的目录树；勾上「同时扫描其他磁盘」才会看 D/E 盘）。工具条只有一个扫描按钮，名字跟着选中状态变：选中了软件叫「扫选中项」（只扫它），没选中叫「扫全系统」（就是原来的卸载残留扫描）。想扫全系统但当前选着软件：按 Esc 或点右上「取消选中」。",
        "安全规则：系统组件与补丁默认隐藏（可勾选显示，但只读不可卸载）；残留列表里系统目录、厂商共享目录（如 Software\\Google）、目录联结一律标「受保护」且勾不上；其他磁盘上的残留与失效启动项默认不勾；注册表项先导出 .reg、启动项移入隔离区可恢复、文件夹先丢回收站，删除前还有一次危险确认。")
    {
        // —— 上半：软件列表 ——
        Theme.StyleListView(_programs);
        _programs.Dock = DockStyle.Fill;
        _programs.HideSelection = false;   // 焦点跑到按钮上时，选中的那一行还要看得出来
        _programs.Columns.Add("软件名称", 300);
        _programs.Columns.Add("版本", 130);
        _programs.Columns.Add("发布者", 180);
        _programs.Columns.Add("大小", 90);
        _programs.Columns.Add("安装日期", 100);
        _programs.Columns.Add("说明", 170);
        // 点空白处 / 按 Esc 都能取消选中（ListView 默认不会自己取消），
        // 这样按钮才会回退到「扫全系统」逻辑。
        _programs.MouseDown += (s, e) =>
        {
            if (e.Button == MouseButtons.Left && _programs.HitTest(e.Location).Item == null)
            {
                ClearProgramSelection();
                return;
            }
            ListUi.SelectUnderCursor(_programs, e);
        };
        _programs.KeyDown += (s, e) =>
        {
            if (e.KeyCode == Keys.Escape) { ClearProgramSelection(); e.Handled = true; }
        };
        _programs.SelectedIndexChanged += (s, e) => OnProgramSelected();
        _programs.DoubleClick += async (s, e) => await UninstallAsync(quiet: false);
        _programs.ContextMenuStrip = ListUi.Build(
            new ListUi.MenuItem
            {
                Text = "卸载这个软件", Bold = true,
                Action = lv => _ = UninstallAsync(false),
                EnabledWhen = lv => !_busy && FocusedProgram(lv)?.CanUninstall == true
            },
            new ListUi.MenuItem
            {
                Text = "打开安装目录",
                Action = lv => { var p = FocusedProgram(lv); if (p != null && !string.IsNullOrEmpty(p.InstallLocation)) ListUi.OpenLocation(p.InstallLocation); },
                EnabledWhen = lv => !string.IsNullOrEmpty(FocusedProgram(lv)?.InstallLocation)
            },
            new ListUi.MenuItem
            {
                Text = "复制卸载命令",
                Action = lv => { var p = FocusedProgram(lv); if (p != null) { try { Clipboard.SetText(p.UninstallString); } catch { } } },
                EnabledWhen = lv => !string.IsNullOrEmpty(FocusedProgram(lv)?.UninstallString)
            },
            new ListUi.MenuItem
            {
                Text = "复制注册表路径",
                Action = lv => { var p = FocusedProgram(lv); if (p != null) { try { Clipboard.SetText(p.FullRegistry); } catch { } } },
                EnabledWhen = lv => FocusedProgram(lv) != null
            },
            new ListUi.MenuItem
            {
                Text = "扫描它的残留", SeparatorBefore = true,
                Action = lv => _ = ScanLeftoversAsync(),
                EnabledWhen = lv => !_busy && FocusedProgram(lv) != null
            },
            new ListUi.MenuItem
            {
                Text = "取消选中（改为扫全系统）", SeparatorBefore = true,
                Action = lv => ClearProgramSelection(),
                EnabledWhen = lv => !_busy && lv.SelectedItems.Count > 0
            },
            new ListUi.MenuItem
            {
                Text = "显示 / 隐藏系统组件与补丁",
                Action = lv => { _showSystem.Checked = !_showSystem.Checked; },
                EnabledWhen = lv => !_busy
            });

        _search.Dock = DockStyle.Top;
        _search.Height = 28;
        _search.BorderStyle = BorderStyle.FixedSingle;
        _search.Font = Theme.Text9;
        _search.ForeColor = Theme.SubText;
        _search.Text = "搜索软件名 / 发布者（输入即过滤）";
        _search.GotFocus += (s, e) => { if (_search.Text.StartsWith("搜索软件名")) { _search.Text = ""; _search.ForeColor = Theme.Text; } };
        _search.LostFocus += (s, e) => { if (string.IsNullOrWhiteSpace(_search.Text)) { _search.Text = "搜索软件名 / 发布者（输入即过滤）"; _search.ForeColor = Theme.SubText; } };
        _search.TextChanged += (s, e) => FillPrograms();

        // 标题行右侧的开关：默认不显示系统组件 / 补丁
        var headRow = new Panel { Dock = DockStyle.Top, Height = 26, BackColor = Theme.Bg };
        _showSystem.Text = "显示系统组件 / 补丁";
        _showSystem.Dock = DockStyle.Right;
        _showSystem.Width = 168;
        _showSystem.AutoSize = false;
        _showSystem.Font = Theme.Text9;
        _showSystem.ForeColor = Theme.SubText;
        _showSystem.TextAlign = ContentAlignment.MiddleLeft;
        _showSystem.Cursor = Cursors.Hand;
        _showSystem.CheckedChanged += (s, e) =>
        {
            FillPrograms();
            if (!_busy && _loaded) Say($"已{(_showSystem.Checked ? "显示" : "隐藏")}系统组件与补丁，当前列表 {_programs.Items.Count} 项。");
        };
        var topHead = new Label
        {
            Text = "① 已安装的程序（双击 = 卸载）", Dock = DockStyle.Fill, Height = 24,
            Font = Theme.Bold9, ForeColor = Theme.Text, TextAlign = ContentAlignment.MiddleLeft
        };
        // 显式的「取消选中」入口：列表被数据填满时没有空白可点，只靠 Esc 不好发现
        var clearSel = new LinkLabel
        {
            Text = "取消选中", Dock = DockStyle.Right, Width = 82, Height = 22,
            Font = Theme.Text9, TextAlign = ContentAlignment.MiddleCenter,
            LinkColor = Theme.SubText, ActiveLinkColor = Theme.Primary, VisitedLinkColor = Theme.SubText,
            LinkBehavior = LinkBehavior.HoverUnderline, Cursor = Cursors.Hand, BackColor = Theme.Bg
        };
        var tipClear = new ToolTip();
        tipClear.SetToolTip(clearSel, "取消上面列表里的选中，按钮会从「扫选中项」变回「扫全系统」（等同按 Esc）");
        clearSel.LinkClicked += (s, e) =>
        {
            if (_programs.SelectedItems.Count == 0) { Say("当前没有选中任何软件，按钮本来就是「扫全系统」。"); return; }
            ClearProgramSelection();
            Say("已取消选中：按钮变成「扫全系统」= 原来的卸载残留扫描。");
        };
        headRow.Controls.Add(topHead);
        headRow.Controls.Add(clearSel);
        headRow.Controls.Add(_showSystem);

        var top = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };
        top.Controls.Add(_programs);
        top.Controls.Add(_search);
        top.Controls.Add(headRow);

        // —— 下半：残留列表 ——
        Theme.StyleListView(_leftovers);
        _leftovers.CheckBoxes = true;
        _leftovers.ShowItemToolTips = true;   // 说明写长了也能悬停看全文
        _leftovers.Dock = DockStyle.Fill;
        _leftovers.Columns.Add("名称", 240);
        _leftovers.Columns.Add("类型", 92);
        _leftovers.Columns.Add("位置", 330);
        _leftovers.Columns.Add("大小", 62);
        _leftovers.Columns.Add("说明", 240);
        _leftovers.ItemChecked += (s, e) => UpdateCount();
        _leftovers.MouseDown += (s, e) => ListUi.SelectUnderCursor(_leftovers, e);
        _leftovers.ItemCheck += (s, e) =>
        {
            // 受保护项永远勾不上
            if (e.Index >= 0 && _leftovers.Items[e.Index].Tag is LeftoverItem it && it.IsProtected)
                e.NewValue = CheckState.Unchecked;
        };
        _leftovers.ContextMenuStrip = ListUi.Build(
            new ListUi.MenuItem
            {
                Text = "打开所在文件夹", Bold = true,
                Action = lv =>
                {
                    switch (FocusedTag(lv))
                    {
                        case LeftoverItem it when it.Kind == LeftoverKind.Folder:
                            ListUi.OpenLocation(it.Path); break;
                        case ResidueItem r when !string.IsNullOrEmpty(r.TargetPath):
                            ListUi.OpenLocation(r.TargetPath); break;
                    }
                },
                EnabledWhen = lv => FocusedTag(lv) is LeftoverItem li2 && li2.Kind == LeftoverKind.Folder
                                    || FocusedTag(lv) is ResidueItem ri && !string.IsNullOrEmpty(ri.TargetPath)
            },
            new ListUi.MenuItem
            {
                Text = "复制路径",
                Action = lv =>
                {
                    var text = FocusedTag(lv) switch
                    {
                        LeftoverItem it => it.Path,
                        ResidueItem r => string.IsNullOrEmpty(r.TargetPath) ? r.FullRegistry : r.TargetPath,
                        _ => null
                    };
                    if (!string.IsNullOrEmpty(text)) { try { Clipboard.SetText(text); } catch { } }
                },
                EnabledWhen = lv => FocusedTag(lv) != null
            },
            new ListUi.MenuItem
            {
                Text = "复制注册表路径",
                Action = lv =>
                {
                    var text = FocusedTag(lv) switch
                    {
                        LeftoverItem it => it.Kind == LeftoverKind.Folder ? null : $"{it.HiveName}\\{it.RegistryPath}",
                        ResidueItem r => r.Kind == ResidueKind.BrokenEntry ? r.FullRegistry : null,
                        _ => null
                    };
                    if (!string.IsNullOrEmpty(text)) { try { Clipboard.SetText(text); } catch { } }
                },
                EnabledWhen = lv => FocusedTag(lv) is LeftoverItem || (FocusedTag(lv) is ResidueItem r2 && r2.Kind == ResidueKind.BrokenEntry)
            },
            new ListUi.MenuItem
            {
                Text = "全选可删项", SeparatorBefore = true,
                Action = lv => SetAll(true),
                EnabledWhen = lv => !_busy && lv.Items.Count > 0
            },
            new ListUi.MenuItem
            {
                Text = "全不选",
                Action = lv => SetAll(false),
                EnabledWhen = lv => !_busy && lv.Items.Count > 0
            },
            new ListUi.MenuItem
            {
                Text = "删除勾选项", Bold = true,
                Action = lv => _ = DeleteCheckedAsync(),
                EnabledWhen = lv => !_busy && lv.CheckedItems.Count > 0
            });

        _leftTitle.Text = "② 残留：选中软件 → 按钮「扫选中项」只扫它；没选中（Esc / 右上「取消选中」）→ 按钮变「扫全系统」，点它就是全系统卸载残留扫描";
        _leftTitle.Dock = DockStyle.Top;
        _leftTitle.Height = 24;
        _leftTitle.Font = Theme.Bold9;
        _leftTitle.ForeColor = Theme.Text;
        _leftTitle.TextAlign = ContentAlignment.MiddleLeft;

        var bottom = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };
        bottom.Controls.Add(_leftovers);
        bottom.Controls.Add(_leftTitle);

        var split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Horizontal,
            SplitterWidth = 6,
            BackColor = Theme.Border,
            Panel1MinSize = 140,
            Panel2MinSize = 120
        };
        split.Panel1.Controls.Add(top);
        split.Panel2.Controls.Add(bottom);
        Body.Controls.Add(split);
        Body.Padding = new Padding(0, 0, 0, 4);

        AddButton("刷新列表", (s, e) => _ = ReloadAsync(), primary: true, width: 84);
        AddButton("卸载选中", (s, e) => _ = UninstallAsync(false), width: 88);
        AddButton("静默卸载", (s, e) => _ = UninstallAsync(true), width: 88);
        _btnScan = AddButton("扫全系统", (s, e) => _ = ScanLeftoversAsync(), width: 92);
        AddButton("删除勾选项", (s, e) => _ = DeleteCheckedAsync(), width: 100, danger: true);

        // 按钮名字和悬停提示都跟着「有没有选中软件」实时变（v1.5.10 起只保留这一个扫描按钮）
        UpdateScanLabel();

        // 目录扫描范围：默认只扫系统盘；勾上才去看其他固定磁盘（D/E…），且这些项默认不勾
        _scanOtherDrives.Text = "同时扫描其他磁盘";
        _scanOtherDrives.AutoSize = true;
        _scanOtherDrives.Font = Theme.Text9;
        _scanOtherDrives.ForeColor = Theme.SubText;
        _scanOtherDrives.Margin = new Padding(6, 9, 0, 0);
        _scanOtherDrives.Cursor = Cursors.Hand;
        _tips.SetToolTip(_scanOtherDrives,
            "空目录 / 空目录树默认只扫系统盘（程序目录、ProgramData、AppData）。\n勾上后额外看 D/E 等固定磁盘：盘根一级目录 + 盘内 Program Files、ProgramData。\n注册表残留本来就与盘符无关，任何时候都全盘扫。");
        Toolbar.Controls.Add(_scanOtherDrives);

        Say("还没有加载列表。点「刷新列表」读取本机已安装的软件。");
    }

    /// <summary>
    /// 「当前选中的软件」只看 SelectedItems——不能用 ListUi.Focused：
    /// 那个会先返回 FocusedItem，而 SelectedItems.Clear() 之后焦点框 item 仍然挂着，
    /// 于是「取消选中」后按钮还以为选着某个软件（v1.5.4 修的就是这个）。
    /// </summary>
    private static InstalledProgram FocusedProgram(ListView lv)
        => lv != null && lv.SelectedItems.Count > 0 ? lv.SelectedItems[0].Tag as InstalledProgram : null;
    private static LeftoverItem FocusedLeftover(ListView lv) => ListUi.Focused(lv)?.Tag as LeftoverItem;

    /// <summary>按钮该叫什么：选中了软件 → 扫选中项；没选中 → 扫全系统（纯函数，便于回归测试）。</summary>
    public static string ScanButtonText(InstalledProgram p) => p == null ? "扫全系统" : "扫选中项";

    /// <summary>
    /// 这个按钮到底扫谁，名字必须自己说清楚（v1.5.8）：
    /// 选中了软件 → 「扫选中项」，只扫它；没选中 → 「扫全系统」，就是原来的「卸载残留」。
    /// 以前固定叫「扫描残留」，未选中时也在扫全系统，名字和动作对不上。
    /// </summary>
    private void UpdateScanLabel()
    {
        if (_btnScan == null) return;
        var p = FocusedProgram(_programs);
        _btnScan.Text = ScanButtonText(p);
        if (p == null)
        {
            _tips.SetToolTip(_btnScan, "当前没选中软件：按「卸载残留」的逻辑扫全系统（失效登记项 + 空文件夹 + 空目录树 + 失效启动项）。\n想只扫某一个软件：先在列表里选中它，按钮会变成「扫选中项」。");
        }
        else
        {
            _tips.SetToolTip(_btnScan, $"只扫「{p.Name}」留下的注册表键和磁盘文件夹。\n想扫全系统：按 Esc 或点右上「取消选中」，按钮会变成「扫全系统」。");
        }
    }
    private static object FocusedTag(ListView lv) => ListUi.Focused(lv)?.Tag;

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible && !_loaded && !_busy) _ = ReloadAsync();
    }

    // ---------------- 软件列表 ----------------

    public async Task ReloadAsync()
    {
        if (_busy) return;
        var job = Host.BeginJob("读取已安装程序");
        if (job == null) return;
        _busy = true;
        try
        {
            Say("正在读取注册表里的已安装程序…");
            _all = await Task.Run(InstalledPrograms.Load, job.Cts.Token);
            FillPrograms();
            _loaded = true;
            UpdateScanLabel();     // 刷新列表会清掉选中，按钮名字跟着回到「扫全系统」
            Say(CountText());
            Log.Info($"[卸载] 已安装程序 {_all.Count} 个（显示 {_programs.Items.Count} 个）");
        }
        catch (OperationCanceledException) { Say("已取消读取"); }
        catch (Exception ex)
        {
            Log.Error("[卸载] 读取已安装程序失败", ex);
            Say("读取失败：" + ex.Message, true);
        }
        finally
        {
            _busy = false;
            Host.EndJob(job);
        }
    }

    private string SearchText => _search.Text.StartsWith("搜索软件名") ? "" : _search.Text.Trim();

    /// <summary>系统组件 / 补丁包：默认不显示，勾了「显示系统组件 / 补丁」才列出来（只是看得见，仍然卸不了）。</summary>
    private static bool IsHiddenByDefault(InstalledProgram p) => p.IsSystemComponent || p.IsUpdate;

    private string CountText()
    {
        int hidden = _all.Count(IsHiddenByDefault);
        var text = $"共 {_programs.Items.Count} 个已安装程序（可用「卸载选中」或双击卸载）";
        if (hidden > 0 && !_showSystem.Checked) text += $"；已隐藏系统组件与补丁 {hidden} 个（勾「显示系统组件 / 补丁」可看）";
        return text;
    }

    private void FillPrograms()
    {
        var keyword = SearchText;
        var list = _all.Where(p => _showSystem.Checked || !IsHiddenByDefault(p)).ToList();
        if (keyword.Length > 0)
            list = list.Where(p => p.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                                   || p.Publisher.Contains(keyword, StringComparison.OrdinalIgnoreCase)).ToList();

        _programs.BeginUpdate();
        _programs.Items.Clear();
        foreach (var p in list)
        {
            var li = new ListViewItem(p.Name);
            li.SubItems.Add(p.Version);
            li.SubItems.Add(p.Publisher);
            li.SubItems.Add(p.SizeText);
            li.SubItems.Add(p.DateText);
            li.SubItems.Add(p.Note);
            li.Tag = p;
            if (!p.CanUninstall) li.ForeColor = Theme.SubText;
            if (ReferenceEquals(p, _current)) li.Selected = true;
            _programs.Items.Add(li);
        }
        _programs.EndUpdate();
    }

    /// <summary>取消选中软件（点空白处、按 Esc、右键菜单都走这里）。</summary>
    private void ClearProgramSelection()
    {
        if (_busy) return;
        _programs.SelectedItems.Clear();
        _programs.SelectedIndices.Clear();
        // FocusedItem 不会随 SelectedItems.Clear() 一起清掉，不清的话它还会被当成"选中的软件"
        _programs.FocusedItem = null;
        _programs.Invalidate();
        _current = null;
        UpdateScanLabel();
        Say("已取消选中：按钮已变成「扫全系统」，点它就是原来的卸载残留扫描。");
    }

    private void OnProgramSelected()
    {
        _current = FocusedProgram(_programs);
        if (_current == null)
        {
            // 取消选中：后面的「扫描残留」不再沿用上一次那个软件，而是回退到全系统卸载残留
            UpdateScanLabel();
            if (!_busy) Say("已取消选中软件：按钮变成「扫全系统」，点它就是原来的卸载残留扫描。");
            return;
        }
        UpdateScanLabel();
        if (!_busy)
            Say($"已选中「{_current.Name}」：点「卸载选中」卸它；按钮已变成「扫选中项」，只扫它；按 Esc 或点「取消选中」改回扫全系统。");
    }

    // ---------------- 卸载 ----------------

    private async Task UninstallAsync(bool quiet)
    {
        if (_busy) return;
        var p = FocusedProgram(_programs);
        if (p == null) { MessageBox.Show(FindForm(), "请先在上面选中要卸载的软件。", "提示"); return; }
        if (!p.CanUninstall)
        {
            MessageBox.Show(FindForm(),
                $"「{p.Name}」不能从这里卸载：{p.Note}。\n\n选中它后点「扫选中项」可以查看它留下的东西。",
                "不能卸载", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var cmd = UninstallEngine.BuildCommand(p, quiet);
        var impacts = new List<string>
        {
            $"将启动「{p.Name}」自带的卸载程序（等同于控制面板里点卸载）",
            "卸载向导可能会弹它自己的窗口，请按它的提示走完",
            $"实际执行：{(cmd == null ? p.UninstallString : cmd.Display)}",
            "卸载完成后本程序会自动扫描注册表与磁盘残留，由你勾选后再删",
            "有的软件卸载后要求重启系统；卸载前它自己的数据请先备份"
        };
        if (!DangerConfirmForm.Ask(FindForm(),
                quiet ? "静默卸载" : "卸载软件",
                $"即将卸载「{p.Name}」，这个动作由软件自己的卸载程序执行，无法撤销。",
                impacts.ToArray(),
                "我已了解，并已备份该软件里的重要数据"))
            return;

        var job = Host.BeginJob("卸载：" + p.Name);
        if (job == null) return;
        _busy = true;
        try
        {
            Say($"正在卸载「{p.Name}」…（等它自己的卸载程序结束，可能需要你在它的窗口里点几下）");
            Host.SetStatus($"正在卸载：{p.Name}");
            var (ok, message) = await UninstallEngine.RunAsync(p, quiet, job.Cts.Token);
            _current = p;
            Log.Info($"[卸载] {p.Name} → {(ok ? "成功" : "未完成")}：{message}");
            MessageBox.Show(FindForm(), message, ok ? "卸载已执行" : "卸载未完成",
                MessageBoxButtons.OK, ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }
        finally
        {
            _busy = false;
            Host.EndJob(job);
        }

        await ReloadAsync();
        await ScanLeftoversAsync(p);
    }

    // ---------------- 残留扫描：单个软件 ----------------

    /// <summary>
    /// 工具条上的「扫选中项 / 扫全系统」：**按当前是否选中软件决定扫什么**，按钮名字跟着变。
    /// 选中了 → 只扫它；没选中（包括刚删完、刚取消选中、刚刷新列表）→ 按原「卸载残留」页的逻辑扫全系统，
    /// 绝不再偷偷沿用上一次那个软件（v1.5.2 修的就是这个）。
    /// </summary>
    private async Task ScanLeftoversAsync()
    {
        var p = FocusedProgram(_programs);
        if (p == null)
        {
            _current = null;
            await ScanSystemResidueAsync("没选中软件 → 按「卸载残留」的逻辑扫全系统");
            return;
        }
        await ScanLeftoversAsync(p);
    }

    private async Task ScanLeftoversAsync(InstalledProgram target)
    {
        if (_busy) return;
        var p = target;
        if (p == null)
        {
            await ScanSystemResidueAsync("没选中软件 → 按「卸载残留」的逻辑扫全系统");
            return;
        }
        _current = p;

        var job = Host.BeginJob("扫描卸载残留：" + p.Name);
        if (job == null) return;
        _busy = true;
        _mode = ListMode.ProgramLeftovers;
        _leftovers.Items.Clear();
        _items = new List<LeftoverItem>();
        _residue = new List<ResidueItem>();
        _leftTitle.Text = $"② 「{p.Name}」的卸载残留";
        try
        {
            Say($"正在扫描「{p.Name}」的残留…");
            var progress = new Progress<string>(s => Say(s));
            // 这个软件是不是还装着（还挂着卸载登记项）：还装着的话，下面这些目录就是它「正在用」的数据，
            // 一律默认不勾，必须自己确认——避免「扫一下就顺手套走正在用的配置」。
            bool stillInstalled = _all.Any(x =>
                string.Equals(x.FullRegistry, p.FullRegistry, StringComparison.OrdinalIgnoreCase));
            _items = await Task.Run(() => UninstallLeftoverScanner.Scan(p, progress, job.Cts.Token), job.Cts.Token);

            _leftovers.BeginUpdate();
            _leftovers.Items.Clear();
            foreach (var it in _items)
            {
                var li = new ListViewItem(it.Name);
                li.SubItems.Add(it.KindText);
                li.SubItems.Add(it.Path);
                li.SubItems.Add(it.SizeText);
                var note = it.IsProtected ? "受保护：" + it.ProtectedReason : it.Detail;
                if (!it.IsProtected && stillInstalled) note += "｜软件仍安装着，这是它在用的";
                li.SubItems.Add(note);
                li.Tag = it;
                if (it.IsProtected) li.ForeColor = Theme.SubText;
                // 软件还装着 → 全部不勾（要你自己确认）；已经卸掉了 → 可删项默认勾上
                else if (!stillInstalled) li.Checked = true;
                _leftovers.Items.Add(li);
            }
            _leftovers.EndUpdate();

            var movable = _items.Count(i => !i.IsProtected);
            var prot = _items.Count(i => i.IsProtected);
            _leftTitle.Text = $"② 「{p.Name}」的卸载残留：共 {_items.Count} 项，可删 {movable} 项" +
                              (prot > 0 ? $"，受保护 {prot} 项" : "") +
                              (stillInstalled && movable > 0 ? "（软件还装着，默认都不勾）" : "");
            if (_items.Count == 0)
                Say($"「{p.Name}」没有发现残留，挺干净。");
            else if (stillInstalled)
                Say($"共 {_items.Count} 项（可删 {movable} 项）。这个软件还在安装状态，下面都是它正在用的东西，默认一项都没勾，确认没用再自己勾。");
            else
                Say($"共发现 {_items.Count} 项残留（可删 {movable} 项），勾选后点「删除勾选项」。");
            Log.Info($"[卸载残留] {p.Name}：{_items.Count} 项（可删 {movable}，仍安装={stillInstalled}）");
        }
        catch (OperationCanceledException) { Say("已取消扫描"); }
        catch (Exception ex)
        {
            Log.Error("[卸载残留] 扫描失败", ex);
            Say("扫描失败：" + ex.Message, true);
        }
        finally
        {
            _busy = false;
            Host.EndJob(job);
        }
    }

    // ---------------- 残留扫描：全系统（原「卸载残留」页） ----------------

    private async Task ScanSystemResidueAsync(string reason = null)
    {
        if (_busy) return;
        var job = Host.BeginJob("扫描全系统卸载残留");
        if (job == null) return;
        _busy = true;
        _residueScanned = false;
        _mode = ListMode.SystemResidue;
        _leftovers.Items.Clear();
        _items = new List<LeftoverItem>();
        _residue = new List<ResidueItem>();
        _leftTitle.Text = "② 全系统卸载残留（正在扫描）";
        Say(string.IsNullOrEmpty(reason)
            ? (_scanOtherDrives.Checked
                ? "正在扫描：先查注册表卸载登记项，再看系统盘与其他磁盘的软件目录，请稍等…"
                : "正在扫描：先查注册表卸载登记项，再逐个看软件目录（只扫系统盘），请稍等…")
            : reason + "：先查注册表卸载登记项，再逐个看软件目录，请稍等…");
        try
        {
            var progress = new Progress<string>(s => Say(s));
            bool withOther = _scanOtherDrives.Checked;
            _residue = await Task.Run(() => ResidueScanner.Scan(progress, job.Cts.Token, withOther), job.Cts.Token);

            _leftovers.BeginUpdate();
            _leftovers.Items.Clear();
            foreach (var it in _residue)
            {
                var li = new ListViewItem(it.Name);
                li.SubItems.Add(it.KindText);
                li.SubItems.Add(it.Kind switch
                {
                    ResidueKind.BrokenEntry => it.FullRegistry,
                    ResidueKind.BrokenStartup => "启动文件夹",
                    _ => it.OnOtherDrive ? "磁盘（" + (Path.GetPathRoot(it.TargetPath)?.TrimEnd('\\') ?? "") + "）" : "磁盘"
                });
                li.SubItems.Add("");
                li.SubItems.Add(it.Detail);
                li.Tag = it;
                // 目录类（含其他磁盘的）默认不勾，注册表失效项默认勾上
                li.Checked = it.Kind == ResidueKind.BrokenEntry;
                _leftovers.Items.Add(li);
            }
            _leftovers.EndUpdate();

            var regCount = _residue.Count(i => i.Kind == ResidueKind.BrokenEntry);
            var emptyCount = _residue.Count(i => i.Kind == ResidueKind.EmptyFolder);
            var treeCount = _residue.Count(i => i.Kind == ResidueKind.EmptyTree);
            var startupCount = _residue.Count(i => i.Kind == ResidueKind.BrokenStartup);
            var otherCount = _residue.Count(i => i.OnOtherDrive);
            _residueScanned = true;
            _leftTitle.Text = $"② 全系统卸载残留：共 {_residue.Count} 项（注册表 {regCount}，启动项 {startupCount}，空目录 {emptyCount}，空目录树 {treeCount}"
                              + (withOther ? $"，其中其他磁盘 {otherCount}" : "") + "）";
            _residueSummary = _leftTitle.Text;
            Say(_residue.Count == 0
                ? (withOther ? "扫描完成：没有发现卸载残留，各磁盘都很干净。" : "扫描完成：没有发现卸载残留，C 盘很干净。")
                : $"扫描完成：{_residue.Count} 项残留（注册表 {regCount}，启动项 {startupCount}，空目录 {emptyCount}，空目录树 {treeCount}"
                  + (withOther ? $"，其他磁盘 {otherCount}" : "") + "）；注册表项已默认勾选，其余要自己勾");
            Log.Info($"[残留] 全系统扫描完成，共 {_residue.Count} 项（注册表 {regCount}，启动项 {startupCount}，其他磁盘 {otherCount}，其他磁盘扫描={withOther}）");
        }
        catch (OperationCanceledException) { Say("已取消扫描"); }
        catch (Exception ex)
        {
            Log.Error("[残留] 扫描失败", ex);
            Say("扫描失败：" + ex.Message, true);
        }
        finally
        {
            _busy = false;
            Host.EndJob(job);
        }
    }

    private void SetAll(bool value)
    {
        foreach (ListViewItem li in _leftovers.Items)
        {
            if (li.Tag is LeftoverItem it && it.IsProtected) continue;
            li.Checked = value;
        }
    }

    private void UpdateCount()
    {
        if (_busy) return;
        if (_mode == ListMode.SystemResidue)
        {
            if (!_residueScanned) return;
            var checkedCount = _leftovers.CheckedItems.Cast<ListViewItem>().Count();
            Say(checkedCount > 0
                ? $"{_residueSummary}，已勾选 {checkedCount} 项"
                : (string.IsNullOrEmpty(_residueSummary) ? "全系统卸载残留：还没扫描" : _residueSummary + "，已勾选 0 项"));
            return;
        }

        var checkedLeftover = _leftovers.CheckedItems.Cast<ListViewItem>().Count(i => i.Tag is LeftoverItem it && !it.IsProtected);
        if (_items.Count == 0) return;
        Say($"共 {_items.Count} 项残留，已勾选 {checkedLeftover} 项（受保护项勾不上）");
    }

    // ---------------- 删除 ----------------

    private async Task DeleteCheckedAsync()
    {
        if (_busy) return;
        if (_mode == ListMode.SystemResidue) { await DeleteSystemResidueAsync(); return; }

        var targets = _leftovers.CheckedItems.Cast<ListViewItem>()
            .Select(i => i.Tag as LeftoverItem)
            .Where(i => i != null && !i.IsProtected)
            .ToList();
        if (targets.Count == 0)
        {
            MessageBox.Show(FindForm(), "请先勾选要删除的残留项（受保护项不能删）。", "提示");
            return;
        }

        var regCount = targets.Count(t => t.Kind != LeftoverKind.Folder);
        var dirCount = targets.Count(t => t.Kind == LeftoverKind.Folder);
        long size = targets.Where(t => t.Kind == LeftoverKind.Folder).Sum(t => t.SizeBytes);

        var impacts = new List<string>();
        if (regCount > 0) impacts.Add($"删除 {regCount} 个注册表项（每项先 reg export 到 regbackup，可双击 .reg 还原）");
        if (dirCount > 0) impacts.Add($"删除 {dirCount} 个文件夹{(size > 0 ? "，约 " + Fmt.Size(size) : "")}：先丢回收站，能捞回来；回收站不可用时才直接删");
        foreach (var t in targets.Take(5)) impacts.Add("  · " + t.Path);
        if (targets.Count > 5) impacts.Add($"  … 等共 {targets.Count} 项");
        impacts.Add("如果里面有程序还需要的配置，下次运行会重新生成；但已经删掉的数据不会自己回来");

        if (!DangerConfirmForm.Ask(FindForm(), "删除卸载残留",
                $"即将删除 {targets.Count} 项残留。", impacts.ToArray()))
            return;

        var job = Host.BeginJob("删除卸载残留");
        if (job == null) return;
        _busy = true;
        var rows = new List<(string key, string value)>();
        int ok = 0, fail = 0;
        try
        {
            for (int i = 0; i < targets.Count; i++)
            {
                job.Cts.Token.ThrowIfCancellationRequested();
                var t = targets[i];
                Say($"正在删除 {i + 1}/{targets.Count}：{t.Name}");
                Host.SetStatus($"正在删除残留 {i + 1}/{targets.Count}：{t.Name}");
                var one = t;
                var (r, err) = await Task.Run(() => { var res = UninstallLeftoverScanner.Delete(one, out var e); return (res, e); }, job.Cts.Token);
                if (r) { ok++; rows.Add((t.Name, "已删除（" + t.KindText + "）")); }
                else { fail++; rows.Add((t.Name, "失败：" + err)); }
            }
        }
        catch (OperationCanceledException) { rows.Add(("", "已取消，剩下的没有动")); }
        finally
        {
            _busy = false;
            Host.EndJob(job);
        }

        ResultDialog.Show(FindForm(), "删除结果",
            $"成功 {ok} 项，失败 {fail} 项。注册表备份在 regbackup 目录；删掉的文件夹在回收站里。",
            rows, "项目", "结果");

        // 删完不再自动重扫刚删的那个软件（以前会一直围着它转，容易误删同一批东西）：
        // 清空选中与列表，按钮回到「扫全系统」，下次点它就是「卸载残留」的逻辑。
        _items = new List<LeftoverItem>();
        _leftovers.Items.Clear();
        _current = null;
        _programs.SelectedItems.Clear();
        _programs.FocusedItem = null;   // 焦点框也要清，否则「扫描残留」还会认它
        UpdateScanLabel();
        _leftTitle.Text = "② 残留已清空：没选中软件，下次点「扫全系统」就是卸载残留扫描";
        Say($"删除完成：成功 {ok}，失败 {fail}。已取消选中，按钮回到「扫全系统」，再点就是全系统卸载残留扫描。");
    }

    /// <summary>全系统残留的删除（原来的删法：注册表项先导 .reg，目录项删除前重新校验）。</summary>
    private async Task DeleteSystemResidueAsync()
    {
        var targets = _leftovers.CheckedItems.Cast<ListViewItem>()
            .Select(i => i.Tag as ResidueItem)
            .Where(i => i != null)
            .ToList();
        if (targets.Count == 0)
        {
            MessageBox.Show(FindForm(), "请先勾选要删除的残留项。", "提示");
            return;
        }

        var treeTargets = targets.Where(t => t.Kind == ResidueKind.EmptyTree).ToList();
        var impacts = new List<string>();
        int regN = targets.Count(t => t.Kind == ResidueKind.BrokenEntry);
        int emptyN = targets.Count(t => t.Kind == ResidueKind.EmptyFolder);
        if (regN > 0) impacts.Add($"删除 {regN} 个注册表项：控制面板「程序和功能」里对应条目会消失，删除前先导出 .reg 备份");
        if (emptyN > 0) impacts.Add($"删除 {emptyN} 个空文件夹（不递归，只删空的那一层）");
        if (treeTargets.Count > 0)
        {
            impacts.Add($"删除 {treeTargets.Count} 个空目录树（整树不含任何文件，删除前会再校验一次）");
            foreach (var t in treeTargets.Take(5)) impacts.Add("  · " + t.TargetPath);
            if (treeTargets.Count > 5) impacts.Add($"  … 等共 {treeTargets.Count} 个");
            impacts.Add("空目录被删后，对应程序下次运行时会自行重建（若它还需要）");
        }

        var startupTargets = targets.Where(t => t.Kind == ResidueKind.BrokenStartup).ToList();
        int startupN = startupTargets.Count;
        if (startupN > 0)
        {
            impacts.Add($"移除 {startupN} 个失效启动项（目标程序已不存在，开机本来也启动不了）");
            foreach (var t in startupTargets.Take(5)) impacts.Add("  · " + t.TargetPath);
            if (startupN > 5) impacts.Add($"  … 等共 {startupN} 个");
            impacts.Add("这些快捷方式会移进隔离区，可在「开机启动项」页一键恢复，不会被直接删掉");
        }

        if (!DangerConfirmForm.Ask(FindForm(), "删除卸载残留",
                $"即将删除 {targets.Count} 项残留，其中注册表项与启动项可还原、目录项不可还原。", impacts.ToArray()))
            return;

        var job = Host.BeginJob("删除卸载残留");
        if (job == null) return;
        _busy = true;
        var rows = new List<(string key, string value)>();
        int ok = 0, fail = 0;
        try
        {
            for (int i = 0; i < targets.Count; i++)
            {
                job.Cts.Token.ThrowIfCancellationRequested();
                var t = targets[i];
                Say($"正在删除 {i + 1}/{targets.Count}：{t.Name}");
                Host.SetStatus($"正在删除残留 {i + 1}/{targets.Count}：{t.Name}");
                var one = t;
                var (r, err) = await Task.Run(() => { var res = ResidueScanner.Delete(one, out var e); return (res, e); }, job.Cts.Token);
                if (r) { ok++; rows.Add((t.Name, "已删除（" + t.KindText + "）")); }
                else { fail++; rows.Add((t.Name, "失败：" + err)); }
            }
        }
        catch (OperationCanceledException) { rows.Add(("", "已取消，剩下的没有动")); }
        finally
        {
            _busy = false;
            Host.EndJob(job);
        }

        ResultDialog.Show(FindForm(), "删除结果",
            $"成功 {ok} 项，失败 {fail} 项。注册表备份在 regbackup 目录，出问题可双击 .reg 还原。",
            rows, "项目", "结果");

        Say($"删除完成：成功 {ok}，失败 {fail}");
        if (!job.CancelRequested) await ScanSystemResidueAsync();
    }
}
