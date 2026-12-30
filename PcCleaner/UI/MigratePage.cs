using System.Windows.Forms;
using PcCleaner.Core;
using PcCleaner.Migrate;

namespace PcCleaner.UI;

/// <summary>【C 盘瘦身】页：扫描大文件/大目录 → 分类 → 迁移（复制+校验+联结）→ 回滚。</summary>
public sealed class MigratePage : UserControl
{
    private readonly MainForm _host;
    private readonly ListView _list = new();
    private readonly NumericUpDown _threshold = new();
    private readonly TextBox _target = new();
    private readonly CheckBox _chkAdvanced = new();
    private readonly CheckBox _chkStrict = new();
    private readonly CheckBox _chkShortcut = new();
    private readonly ProgressBar _bar = new();
    private readonly Label _phase = new();
    private readonly Label _recordsInfo = new();
    private readonly Label _selectionInfo = new();
    private readonly ToolTip _tips = new();
    private readonly Button _btnScan;
    private readonly Button _btnMigrate;
    private readonly Button _btnRollback;
    private readonly Button _btnLinks;
    private readonly Migrator _migrator = new();
    private readonly BigItemScanner _scanner = new();

    private CancellationTokenSource _cts;
    private bool _busy;
    private int _scanGen;
    private string _blockHintPath;
    private List<MigrateItem> _items = new();

    public MigratePage(MainForm host)
    {
        _host = host;
        BackColor = Theme.Bg;

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, BackColor = Theme.Bg };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 122f));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 44f));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 40f));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 46f));

        // 标题
        var head = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };
        var title = Theme.Label("C 盘大文件 / 软件迁移", false, Theme.Text112);
        title.Location = new Point(0, 0);
        var desc = Theme.Label("绿色软件迁移后会在原位置建立 NTFS 目录联结，软件仍按原来的 C:\\ 路径访问，感知不到已经换盘。", true);
        desc.Location = new Point(0, 28);
        var desc2 = Theme.Label("安装版软件建议卸载后重装到目标盘；高级模式会先备份注册表再替换安装路径（实验性功能）。", true);
        desc2.Location = new Point(0, 50);
        var desc3 = Theme.Label("【风险】列 = 路径规则 + 系统组件识别（系统服务映像所在目录、注册表登记的安装路径、含联结的目录），受保护的条目无法勾选与迁移。", true);
        desc3.Location = new Point(0, 70);
        desc3.ForeColor = Color.FromArgb(190, 110, 20);
        var desc4 = Theme.Label("迁移目录不会改变路径（原位置留 NTFS 联结）；迁移单文件会真正移动文件，路径改变后按绝对路径打开它的程序将失效。", true);
        desc4.Location = new Point(0, 90);
        desc4.ForeColor = Color.FromArgb(190, 110, 20);
        head.Controls.Add(title);
        head.Controls.Add(desc);
        head.Controls.Add(desc2);
        head.Controls.Add(desc3);
        head.Controls.Add(desc4);
        root.Controls.Add(head, 0, 0);

        // 第一行：阈值 + 目标目录
        var row1 = new FlowLayoutPanel { Dock = DockStyle.Fill, BackColor = Theme.Bg, WrapContents = false, Padding = new Padding(0, 4, 0, 0) };
        row1.Controls.Add(Theme.Label("扫描阈值", false, Theme.Text9));
        _threshold.Width = 90;
        _threshold.Minimum = 50;
        _threshold.Maximum = 1024 * 200;
        _threshold.Increment = 100;
        _threshold.Value = Math.Clamp(_host.Cfg.ScanThresholdMB, 50, 1024 * 200);
        _threshold.Margin = new Padding(6, 4, 4, 0);
        row1.Controls.Add(_threshold);
        var mb = Theme.Label("MB 以上", true);
        mb.Margin = new Padding(0, 6, 16, 0);
        row1.Controls.Add(mb);
        row1.Controls.Add(Theme.Label("迁移目标目录", false, Theme.Text9));
        _target.Width = 300;
        _target.Text = _host.Cfg.MigrateTarget;
        _target.Margin = new Padding(6, 4, 6, 0);
        row1.Controls.Add(_target);

        var btnBrowse = Theme.GhostButton("浏览…", 78, 30);
        btnBrowse.Margin = new Padding(0, 2, 10, 0);
        btnBrowse.Click += (s, e) =>
        {
            using var dlg = new FolderBrowserDialog { Description = "选择迁移目标目录（建议 D 盘或 E 盘的 NTFS 分区）" };
            if (dlg.ShowDialog(this) == DialogResult.OK)
            {
                _target.Text = dlg.SelectedPath;
                _host.Cfg.MigrateTarget = dlg.SelectedPath;
                _host.Cfg.Save();
            }
        };
        row1.Controls.Add(btnBrowse);

        _btnScan = Theme.PrimaryButton("扫描 C 盘", 108, 30);
        _btnScan.Margin = new Padding(0, 2, 10, 0);
        _btnScan.Click += async (s, e) => await ScanAsync();
        row1.Controls.Add(_btnScan);
        root.Controls.Add(row1, 0, 1);

        // 第二行：操作 + 选项
        var row2 = new FlowLayoutPanel { Dock = DockStyle.Fill, BackColor = Theme.Bg, WrapContents = false, Padding = new Padding(0, 4, 0, 0) };
        _btnMigrate = Theme.PrimaryButton("迁移选中项", 118, 30);
        _btnMigrate.Margin = new Padding(0, 0, 8, 0);
        _btnMigrate.Click += BtnMigrate_Click;
        _btnRollback = Theme.GhostButton("迁移记录 / 回滚", 130, 30);
        _btnRollback.Margin = new Padding(0, 0, 8, 0);
        _btnRollback.Click += (s, e) => OpenRollback();
        _btnLinks = Theme.GhostButton("联结管理", 100, 30);
        _btnLinks.Margin = new Padding(0, 0, 8, 0);
        _btnLinks.Click += (s, e) => OpenJunctionManager();
        // 空间分析：先看清空间被谁占了，再决定迁移/清理哪一块
        var btnMap = Theme.GhostButton("空间分析", 100, 30);
        btnMap.Margin = new Padding(0, 0, 16, 0);
        btnMap.Click += (s, e) =>
        {
            using var dlg = new SpaceMapDialog(@"C:\");
            dlg.ShowDialog(FindForm());
        };

        _chkAdvanced.Text = "高级模式(实验性)";
        _chkAdvanced.AutoSize = true;
        _chkAdvanced.Font = Theme.Small;
        _chkAdvanced.ForeColor = Theme.Danger;
        // 不记忆：改注册表这件事宁可每次都要用户重新勾一次，避免上次开着、这次忘了就误改
        _chkAdvanced.Checked = false;
        _chkAdvanced.Margin = new Padding(0, 6, 12, 0);

        _chkStrict.Text = "MD5 严格校验";
        _chkStrict.AutoSize = true;
        _chkStrict.Font = Theme.Small;
        _chkStrict.Checked = _host.Cfg.StrictHashVerify;
        _chkStrict.Margin = new Padding(0, 6, 12, 0);
        _chkStrict.CheckedChanged += (s, e) => { _host.Cfg.StrictHashVerify = _chkStrict.Checked; _host.Cfg.Save(); };

        _tips = new ToolTip();
        _tips.SetToolTip(_chkAdvanced, "只影响“安装版软件”：迁移后把注册表卸载项里指向旧路径的值改到新位置。"
            + "\n每次启动都会重置为关闭，勾选后迁移前还会再确认一次。");
        _tips.SetToolTip(_chkStrict, "逐个文件比对 MD5（要读两遍盘，大目录耗时约翻倍）；"
            + "\n只想要“大小 + 文件数”的快速校验就不用勾。");

        _chkShortcut.Text = "留快捷方式";
        _chkShortcut.AutoSize = true;
        _chkShortcut.Font = Theme.Small;
        _chkShortcut.Checked = _host.Cfg.CreateShortcutForFiles;
        _chkShortcut.Margin = new Padding(0, 6, 12, 0);
        _chkShortcut.CheckedChanged += (s, e) => { _host.Cfg.CreateShortcutForFiles = _chkShortcut.Checked; _host.Cfg.Save(); };

        _recordsInfo.AutoSize = true;
        _recordsInfo.Font = Theme.Small;
        _recordsInfo.ForeColor = Theme.SubText;
        _recordsInfo.Margin = new Padding(12, 8, 0, 0);

        _selectionInfo.AutoSize = true;
        _selectionInfo.Font = Theme.Bold9;
        _selectionInfo.ForeColor = Theme.Primary;
        _selectionInfo.Margin = new Padding(12, 6, 0, 0);

        row2.Controls.Add(_btnMigrate);
        row2.Controls.Add(_btnRollback);
        row2.Controls.Add(_btnLinks);
        row2.Controls.Add(btnMap);
        row2.Controls.Add(_chkAdvanced);
        row2.Controls.Add(_chkStrict);
        row2.Controls.Add(_chkShortcut);
        row2.Controls.Add(_recordsInfo);
        row2.Controls.Add(_selectionInfo);
        root.Controls.Add(row2, 0, 2);

        // 列表
        Theme.StyleListView(_list);
        _list.MultiSelect = true;
        _list.CheckBoxes = true;
        _list.Dock = DockStyle.Fill;
        _list.Columns.Add("名称", 200);
        _list.Columns.Add("类型", 90);
        _list.Columns.Add("风险", 130);
        _list.Columns.Add("大小", 90);
        _list.Columns.Add("识别依据 / 路径", 450);
        _list.DoubleClick += (s, e) => ShowItemDetail();
        _list.MouseDown += (s, e) => ListUi.SelectUnderCursor(_list, e);
        _list.ItemChecked += (s, e) => UpdateSelectionInfo();
        _list.ItemCheck += (s, e) =>
        {
            if (e.NewValue != CheckState.Checked) return;
            var mi = _list.Items[e.Index].Tag as MigrateItem;
            if (mi == null || mi.Guard != GuardLevel.Block) return;
            e.NewValue = CheckState.Unchecked;   // 受保护项直接勾不上
            if (_blockHintPath != mi.Path)
            {
                _blockHintPath = mi.Path;
                _host.SetStatus("该项受保护，不能迁移：" + mi.Reason);
            }
        };
        _list.ContextMenuStrip = BuildListMenu();
        root.Controls.Add(_list, 0, 3);

        // 进度
        var foot = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };
        _bar.Width = 320;
        _bar.Height = 20;
        _bar.Maximum = 100;
        _bar.Location = new Point(0, 12);
        _phase.AutoSize = true;
        _phase.Font = Theme.Small;
        _phase.ForeColor = Theme.SubText;
        _phase.Location = new Point(334, 14);
        _phase.Text = "双击列表行可查看识别依据";
        foot.Controls.Add(_bar);
        foot.Controls.Add(_phase);
        root.Controls.Add(foot, 0, 4);

        Controls.Add(root);
        RefreshLists();
        UpdateSelectionInfo();
    }

    public void RefreshLists()
    {
        var active = _host.Migrations.Records.Count(r => r.Status == "Active");
        _recordsInfo.Text = $"记录 {active} 条";
    }

    public async Task ScanAsync()
    {
        if (_busy) return;

        if (string.IsNullOrWhiteSpace(_target.Text))
        {
            MessageBox.Show(this, "请先选择迁移目标目录。", "提示");
            return;
        }

        _host.Cfg.MigrateTarget = _target.Text.Trim();
        _host.Cfg.ScanThresholdMB = (long)_threshold.Value;
        _host.Cfg.Save();

        var job = _host.BeginJob("C 盘瘦身扫描");
        if (job == null) return;

        _busy = true;
        SetBusyUi(true);
        _cts = CancellationTokenSource.CreateLinkedTokenSource(job.Cts.Token);
        _bar.Style = ProgressBarStyle.Marquee;
        _phase.Text = "正在扫描，目录较大时需要几分钟…";
        _list.Items.Clear();
        _items.Clear();

        try
        {
            long threshold = (long)_threshold.Value * 1024 * 1024;
            var gen = ++_scanGen;
            var progress = new Progress<string>(s => { if (gen == _scanGen) _phase.Text = s; });
            var items = await _scanner.ScanAsync(BigItemScanner.DefaultRoots(), threshold, progress, _cts.Token);
            _scanGen++;
            _items = items;
            Populate();
            _phase.Text = $"扫描完成：{items.Count} 项超过 {(long)_threshold.Value} MB，合计 {Fmt.Size(items.Sum(i => i.Size))}";
            _host.SetStatus(_phase.Text);
        }
        catch (OperationCanceledException)
        {
            _scanGen++;
            _phase.Text = "已取消";
        }
        catch (Exception ex)
        {
            _scanGen++;
            Log.Error("C 盘瘦身扫描失败", ex);
            _phase.Text = "扫描失败";
            MessageBox.Show(this, "扫描失败：" + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _bar.Style = ProgressBarStyle.Blocks;
            _bar.Value = 0;
            _busy = false;
            SetBusyUi(false);
            _host.EndJob(job);
        }
    }

    private void Populate()
    {
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var item in _items)
        {
            var li = new ListViewItem(item.Name);
            li.SubItems.Add(item.KindText);
            li.SubItems.Add(PathGuard.LevelText(item.Guard));
            li.SubItems.Add(Fmt.Size(item.Size));
            li.SubItems.Add(item.Reason + "  |  " + item.Path);
            li.Tag = item;
            if (item.Guard == GuardLevel.Block) li.ForeColor = Theme.SubText;
            else if (item.Guard == GuardLevel.Warn) li.ForeColor = Color.FromArgb(190, 110, 20);
            else if (item.Kind == ItemKind.InstalledApp) li.ForeColor = Color.FromArgb(140, 60, 160);
            _list.Items.Add(li);
        }
        _list.EndUpdate();
        UpdateSelectionInfo();
    }

    private void ProbeFocused()
    {
        if (_list.SelectedItems.Count == 0) return;
        var item = (MigrateItem)_list.SelectedItems[0].Tag;
        if (item == null) return;

        _phase.Text = "正在检测占用程序…";
        var found = ProcessLockProbe.Probe(item.Path);
        _phase.Text = "双击列表行可查看识别依据";

        if (found.Count == 0)
        {
            MessageBox.Show(this,
                $"暂未发现运行中的程序占用：\n{item.Path}\n\n" +
                "注意：服务、驱动、计划任务只在使用文件的瞬间才会被检测到，此结果不代表绝对安全。",
                "占用检测", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        MessageBox.Show(this,
            $"以下程序正在使用：\n{item.Path}\n\n" +
            string.Join("\n", found.Select(p => $"· {p.Name}（PID {p.Pid}）—— {p.Kind}")) +
            "\n\n建议关闭这些程序后再迁移，迁移完成后它们应能照常从原路径启动。",
            "检测到占用", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private void ShowItemDetail()
    {
        if (_list.SelectedItems.Count == 0) return;
        var item = (MigrateItem)_list.SelectedItems[0].Tag;
        MessageBox.Show(this,
            $"名称：{item.Name}\n类型：{item.KindText}\n大小：{Fmt.Size(item.Size)}\n" +
            $"风险：{PathGuard.LevelText(item.Guard)}\n识别依据：{item.Reason}\n\n路径：{item.Path}",
            "条目详情", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private ContextMenuStrip BuildListMenu()
    {
        return ListUi.Build(
            new ListUi.MenuItem
            {
                Text = "打开所在文件夹",
                Bold = true,
                Action = lv =>
                {
                    var mi = ListUi.Focused(lv)?.Tag as MigrateItem;
                    if (mi == null) return;
                    ListUi.OpenLocation(mi.Path);
                },
                EnabledWhen = lv => ListUi.Focused(lv) != null
            },
            new ListUi.MenuItem
            {
                Text = "条目详情",
                Action = lv => ShowItemDetail(),
                EnabledWhen = lv => ListUi.Focused(lv) != null
            },
            new ListUi.MenuItem
            {
                Text = "检测占用程序",
                Action = lv => ProbeFocused(),
                EnabledWhen = lv => !_busy && ListUi.Focused(lv) != null
            },
            new ListUi.MenuItem
            {
                Text = "复制路径",
                Action = lv =>
                {
                    var mi = ListUi.Focused(lv)?.Tag as MigrateItem;
                    if (mi == null) return;
                    try { Clipboard.SetText(mi.Path); } catch { }
                },
                EnabledWhen = lv => ListUi.Focused(lv) != null
            },
            new ListUi.MenuItem
            {
                // 用户判断"这个目录我清楚它的用途、必须留在原处"，就一键拉进排除名单：
                // 下次扫描不再出现，迁移端也会拒绝，避免手滑勾错
                Text = "从此处排除（不再列出 / 拒绝迁移）",
                Action = lv =>
                {
                    var mi = ListUi.Focused(lv)?.Tag as MigrateItem;
                    if (mi == null) return;
                    ExcludeDialog.QuickAdd(this, new[] { mi.Path }, "这条目");
                    _ = ScanAsync();   // 名单变了，重扫一次把排除项从列表里去掉
                },
                EnabledWhen = lv => !_busy && ListUi.Focused(lv) != null
            },
            new ListUi.MenuItem
            {
                Text = "勾选此项",
                SeparatorBefore = true,
                Action = lv => { var it = ListUi.Focused(lv); if (it != null) it.Checked = true; },
                EnabledWhen = lv => ListUi.Focused(lv) != null
            },
            new ListUi.MenuItem
            {
                Text = "取消勾选",
                Action = lv => { var it = ListUi.Focused(lv); if (it != null) it.Checked = false; },
                EnabledWhen = lv => ListUi.Focused(lv) != null
            },
            new ListUi.MenuItem { Text = "全选（跳过系统保护目录）", Action = lv => SetAllChecked(true), EnabledWhen = lv => lv.Items.Count > 0 },
            new ListUi.MenuItem { Text = "全不选", Action = lv => SetAllChecked(false), EnabledWhen = lv => lv.Items.Count > 0 },
            new ListUi.MenuItem
            {
                Text = "迁移勾选项",
                Bold = true,
                SeparatorBefore = true,
                Action = lv => BtnMigrate_Click(lv, EventArgs.Empty),
                EnabledWhen = lv => !_busy && lv.CheckedItems.Count > 0
            });
    }

    private void SetAllChecked(bool value)
    {
        foreach (ListViewItem li in _list.Items)
        {
            var mi = li.Tag as MigrateItem;
            if (mi == null) continue;
            li.Checked = value && mi.Guard != GuardLevel.Block;
        }
    }

    private void UpdateSelectionInfo()
    {
        var checkedItems = _list.CheckedItems.Cast<ListViewItem>()
            .Select(i => i.Tag as MigrateItem)
            .Where(i => i != null)
            .ToList();
        _selectionInfo.Text = checkedItems.Count == 0
            ? "未勾选"
            : $"已勾选 {checkedItems.Count} 项 · {Fmt.Size(checkedItems.Sum(i => i.Size))}";
    }

    private List<MigrateItem> CheckedItems()
        => _list.CheckedItems.Cast<ListViewItem>()
            .Select(i => i.Tag as MigrateItem)
            .Where(i => i != null)
            .ToList();

    private async void BtnMigrate_Click(object sender, EventArgs e)
    {
        if (_busy) return;
        var selected = CheckedItems();
        if (selected.Count == 0)
        {
            MessageBox.Show(this, "请先在列表左侧勾选要迁移的项目（也可以右键【全选】后取消个别项）。", "提示");
            return;
        }

        var blocked = selected.Where(i => i.Guard == GuardLevel.Block).ToList();
        if (blocked.Any())
        {
            MessageBox.Show(this,
                "以下项目属于系统保护对象（系统组件 / 含联结的目录 / 系统目录），不允许迁移，已自动移除：\n\n" +
                string.Join("\n", blocked.Take(6).Select(b => "· " + b.Path + "\n  原因：" + b.Reason)) +
                (blocked.Count > 6 ? $"\n… 等共 {blocked.Count} 项" : ""),
                "已跳过", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            selected = selected.Where(i => i.Guard != GuardLevel.Block).ToList();
        }

        if (selected.Count == 0) return;

        var installed = selected.Where(i => i.Kind == ItemKind.InstalledApp).ToList();
        if (installed.Any() && !_chkAdvanced.Checked)
        {
            MessageBox.Show(this,
                "以下项目是写入注册表的安装版软件：\n\n" + string.Join("\n", installed.Select(b => "· " + b.Name)) +
                "\n\n最稳妥的做法是卸载后重新安装到目标盘。\n" +
                "如果确定要直接迁移，请先勾选【高级模式（替换注册表路径，实验性）】。\n\n本次将跳过这些项目。",
                "建议卸载重装", MessageBoxButtons.OK, MessageBoxIcon.Information);
            selected = selected.Where(i => i.Kind != ItemKind.InstalledApp).ToList();
        }

        if (selected.Count == 0) return;

        // 高级模式会动注册表：单独一次危险确认（勾选式），并说明"联结已经保证旧路径可用"
        var installedChecked = selected.Where(i => i.Kind == ItemKind.InstalledApp).ToList();
        if (installedChecked.Any() && _chkAdvanced.Checked)
        {
            var adv = DangerConfirmForm.Ask(this,
                "高级模式：改写注册表安装路径",
                $"将为 {installedChecked.Count} 个安装版软件改写注册表里的安装路径",
                new[]
                {
                    string.Join("、", installedChecked.Take(3).Select(i => i.Name)) + (installedChecked.Count > 3 ? $" 等 {installedChecked.Count} 个" : ""),
                    "改写前会先把该软件的卸载键导出到 %AppData%\\PcCleaner\\regbackup\\app_*.reg",
                    "会替换 DisplayIcon / UninstallString / InstallLocation 里指向旧路径的片段（带引号、带参数的也一并处理）",
                    "目录迁移本身已在原位置保留 NTFS 联结，旧路径依然可用；改写注册表的目的是让“卸载/修复”入口指向新位置",
                    "软件自带路径自检（签名校验、启动器自检）时可能出现异常；改写后卸载/修复失败可用【迁移记录 / 回滚】还原（会自动导回注册表备份）",
                    "如果迁移后发现没改到任何值，程序会明确告出来，不会静默当作成功"
                },
                "我已了解注册表会被改写，仍要继续");
            if (!adv) return;
        }

        var target = _target.Text.Trim();

        // 单文件迁移会真正改变路径（目录迁移是建联结，路径不变），这是两类完全不同的风险，必须单独二次确认
        var fileItems = selected.Where(i => !i.IsFolder).ToList();
        if (fileItems.Any())
        {
            var okFile = DangerConfirmForm.Ask(this,
                "迁移单文件（路径会改变）",
                $"你勾选了 {fileItems.Count} 个单个大文件，它们的路径会被真正改变",
                new[]
                {
                    string.Join("、", fileItems.Take(3).Select(i => i.Name)) + (fileItems.Count > 3 ? $" 等 {fileItems.Count} 个文件" : ""),
                    $"文件会被移动到 {target}，C 盘原路径不再存在，只留一个 .lnk 快捷方式",
                    "任何按绝对路径打开这些文件的程序、脚本、备份任务都会找不到文件",
                    "如果这个文件是某个软件的数据文件，请改用目录迁移（目录会在原位置保留 NTFS 联结，路径不变）",
                    "无法判断时请先取消，把文件所在目录单独迁移更安全"
                },
                "我已了解这些文件的路径会改变，仍要继续");
            if (!okFile) return;
        }

        var warnItems = selected.Where(i => i.Guard == GuardLevel.Warn).ToList();
        if (warnItems.Any())
        {
            var r = MessageBox.Show(this,
                "以下目录位于 Program Files / ProgramData / AppData 等系统或程序目录：\n\n" +
                string.Join("\n", warnItems.Select(b => "· " + b.Path)) +
                "\n\n迁移后会在原位置建立目录联结，通常可正常工作，但个别软件/安全软件可能异常。是否继续？",
                "需要谨慎确认", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
            if (r != DialogResult.OK) return;
        }

        long totalSize = selected.Sum(i => i.Size);

        // 迁移前逐个探测占用：正在被程序使用的目录，复制可能拿到写了一半的文件，切换到联结时程序也会异常
        _host.SetStatus("正在检测占用程序…");
        _phase.Text = "正在检测占用程序…";
        var busy = new Dictionary<string, List<LockedProcess>>(StringComparer.OrdinalIgnoreCase);
        foreach (var it in selected)
        {
            var found = await Task.Run(() => ProcessLockProbe.Probe(it.Path));
            if (found.Count > 0) busy[it.Path] = found;
        }
        _phase.Text = "双击列表行可查看识别依据";
        _host.SetStatus("就绪");

        if (busy.Count > 0)
        {
            var lines = busy.Select(kv =>
            {
                var names = string.Join("、", kv.Value.Select(p => p.Name).Distinct().Take(4));
                return $"· {Path.GetFileName(kv.Key)} —— {names}";
            }).Take(8);
            var r2 = MessageBox.Show(this,
                "以下项目正在被程序使用：\n\n" + string.Join("\n", lines) +
                "\n\n现在迁移的风险：\n" +
                "1) 正在写入的文件可能被复制成不完整内容（大小校验发现不了）；\n" +
                "2) 切换成联结的一瞬间，这些程序可能报错、闪退或找不到文件。\n\n" +
                "建议先关闭上述程序（服务请到【服务】里停止）再迁移。\n\n" +
                "仍要继续迁移吗？",
                "检测到占用程序", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
            if (r2 != DialogResult.OK) return;
        }

        var confirm = MessageBox.Show(this,
            $"将迁移 {selected.Count} 项到 {target}，合计 {Fmt.Size(totalSize)}：\n\n" +
            string.Join("\n", selected.Take(8).Select(i => $"· {i.Name}（{i.KindText}，{Fmt.Size(i.Size)}）")) +
            (selected.Count > 8 ? $"\n… 等共 {selected.Count} 项" : "") +
            "\n\n流程：复制（含空目录与文件属性）→ 校验 → 建立目录联结 → 删除原目录。" +
            "\n目录迁移后原 C 盘路径依然可用（指向新位置），程序不需要改配置。\n迁移期间请勿关闭本程序。是否开始？",
            "确认迁移", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
        if (confirm != DialogResult.OK) return;

        _host.Cfg.MigrateTarget = target;
        _host.Cfg.Save();

        var options = new MigrateOptions
        {
            TargetRoot = target,
            StrictHash = _chkStrict.Checked,
            AdvancedRegistry = _chkAdvanced.Checked,
            CreateShortcut = _host.Cfg.CreateShortcutForFiles,
            CreateJunctionForData = true
        };

        var job = _host.BeginJob("C 盘瘦身迁移");
        if (job == null) return;

        _busy = true;
        SetBusyUi(true);
        _cts = CancellationTokenSource.CreateLinkedTokenSource(job.Cts.Token);
        _bar.Style = ProgressBarStyle.Continuous;

        var done = new List<MigrationRecord>();
        var errors = new List<string>();

        foreach (var item in selected)
        {
            if (_cts.IsCancellationRequested) break;
            _bar.Value = 0;
            _phase.Text = $"正在迁移 {item.Name} …";
            var current = item;
            var progress = new Progress<MigrateProgress>(p =>
            {
                _bar.Value = Math.Clamp(p.Percent, 0, 100);
                _phase.Text = $"{current.Name} · {p.Phase} · {Fmt.Speed(p.Speed)} · {p.Percent}%（{p.FilesDone}/{p.FilesTotal} 文件）";
            });

            try
            {
                var record = await _migrator.MigrateAsync(item, options, progress, _cts.Token);
                done.Add(record);
                _host.SetStatus($"已迁移：{item.Name} -> {record.TargetPath}");
            }
            catch (OperationCanceledException)
            {
                errors.Add(item.Name + "：已取消");
                break;
            }
            catch (Exception ex)
            {
                errors.Add($"{item.Name}：{ex.Message}");
                Log.Error($"迁移失败 {item.Path}", ex);
            }
        }

        _host.Migrations = MigrationStore.Load();
        _host.RefreshDiskInfo();
        RefreshLists();
        _busy = false;
        SetBusyUi(false);
        _host.EndJob(job);
        _phase.Text = $"完成：成功 {done.Count} 项，失败 {errors.Count} 项";

        // 从列表移除已成功的条目
        foreach (ListViewItem li in _list.Items.Cast<ListViewItem>().ToList())
        {
            var mi = (MigrateItem)li.Tag;
            if (done.Any(d => string.Equals(d.SourcePath, mi.Path, StringComparison.OrdinalIgnoreCase)))
                _list.Items.Remove(li);
        }

        var msg = $"迁移成功：{done.Count} 项\n释放 C 盘：约 {Fmt.Size(done.Sum(d => d.Size))}";
        if (errors.Count > 0) msg += "\n\n失败 / 跳过：\n" + string.Join("\n", errors.Take(10));

        // 高级模式：把"到底改了几处"如实报出来，避免用户以为已经改好、其实一处都没匹配上
        var patched = done.Where(d => d.RegChanges > 0).ToList();
        if (_chkAdvanced.Checked && done.Any(d => d.KindText == "安装版软件"))
        {
            var noChange = done.Where(d => d.KindText == "安装版软件" && d.RegChanges == 0).ToList();
            if (patched.Count > 0)
                msg += "\n\n注册表已改写：" + string.Join("\n", patched.Select(d => $"· {Path.GetFileName(d.SourcePath)}：{d.RegChanges} 处")) +
                       "\n备份在 %AppData%\\PcCleaner\\regbackup\\（回滚时会自动导回）。";
            if (noChange.Count > 0)
                msg += "\n\n注意：以下软件在注册表里没找到指向旧路径的值（改写 0 处），未做任何注册表修改：\n" +
                       string.Join("\n", noChange.Select(d => "· " + Path.GetFileName(d.SourcePath))) +
                       "\n（通常是它没写 InstallLocation，或卸载项是 MsiExec.exe /X{GUID} 这种系统方式，这属于正常情况）";
        }

        msg += "\n\n如果迁移后的软件运行异常，可在【迁移记录 / 回滚】里一键还原。";
        MessageBox.Show(this, msg, done.Count > 0 ? "迁移完成" : "迁移未完成",
            MessageBoxButtons.OK, done.Count > 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    }

    private void OpenRollback()
    {
        using var form = new RollbackForm(_host);
        form.ShowDialog(this);
        _host.Migrations = MigrationStore.Load();
        RefreshLists();
        _host.RefreshDiskInfo();
    }

    private void OpenJunctionManager()
    {
        using var form = new JunctionForm();
        form.ShowDialog(this);
    }

    private void SetBusyUi(bool busy)
    {
        _btnScan.Enabled = !busy;
        _btnMigrate.Enabled = !busy;
        _btnRollback.Enabled = !busy;
        _btnLinks.Enabled = !busy;
        _threshold.Enabled = !busy;
        _target.Enabled = !busy;
        _list.Enabled = !busy;
    }
}
