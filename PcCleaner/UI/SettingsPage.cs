using System.Windows.Forms;
using PcCleaner.Core;

namespace PcCleaner.UI;

/// <summary>【设置】页：默认迁移目录、托盘行为、空间提醒、日志入口。</summary>
public sealed class SettingsPage : UserControl
{
    private readonly MainForm _host;
    private readonly TextBox _target = new();
    private readonly CheckBox _chkMinTray = new();
    private readonly CheckBox _chkCloseTray = new();
    private readonly CheckBox _chkWarn = new();
    private readonly CheckBox _chkAutoStart = new();
    private readonly CheckBox _chkShellUnlock = new();
    private readonly Label _autoInfo = new();
    private readonly Button _btnAutoFix;
    private readonly NumericUpDown _warnGb = new();
    private readonly Label _phase = new();
    /// <summary>本页在「同步系统状态到勾选框」时置位，避免把同步动作当成用户点击又写一遍系统。</summary>
    private bool _syncing;
    /// <summary>最近一次在「开机自动启动」勾选框上真实按下鼠标的时间，用来识破非用户点击造成的勾选翻转。</summary>
    private DateTime _lastAutoStartMouseDown = DateTime.MinValue;

    public SettingsPage(MainForm host)
    {
        _host = host;
        BackColor = Theme.Bg;

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = Theme.Bg };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 76f));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 28f));

        var head = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };
        var title = Theme.Label("设置", false, Theme.Text112);
        title.Location = new Point(0, 0);
        var desc = Theme.Label("配置会保存到 %AppData%\\PcCleaner\\config.json，下次启动自动恢复。", true);
        desc.Location = new Point(0, 28);
        head.Controls.Add(title);
        head.Controls.Add(desc);
        root.Controls.Add(head, 0, 0);

        // 设置内容比一屏长时（小窗口 / 高 DPI / 文案变长）必须能滚，所以卡片放进 AutoScroll 面板，
        // 卡片高度按最下面那个控件的 Bottom 动态长高。
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Theme.Bg };
        var card = new Panel { Dock = DockStyle.Top, Height = 640, BackColor = Color.White, Padding = new Padding(20) };

        var t1 = Theme.Label("迁移设置", false, Theme.Bold9);
        t1.Location = new Point(20, 18);
        card.Controls.Add(t1);

        var l1 = Theme.Label("默认迁移目标目录", false, Theme.Text9);
        l1.Location = new Point(20, 50);
        card.Controls.Add(l1);

        _target.Width = 320;
        _target.Location = new Point(150, 47);
        _target.Text = _host.Cfg.MigrateTarget;
        card.Controls.Add(_target);

        var btnBrowse = Theme.GhostButton("浏览…", 78, 28);
        btnBrowse.Location = new Point(480, 45);
        btnBrowse.Click += (s, e) =>
        {
            using var dlg = new FolderBrowserDialog { Description = "选择迁移目标目录（建议 D 盘 NTFS 分区）" };
            if (dlg.ShowDialog(this) == DialogResult.OK) _target.Text = dlg.SelectedPath;
        };
        card.Controls.Add(btnBrowse);

        var t2 = Theme.Label("托盘与提醒", false, Theme.Bold9);
        t2.Location = new Point(20, 98);
        card.Controls.Add(t2);

        _chkMinTray.Text = "最小化到系统托盘（而不是任务栏）";
        _chkMinTray.AutoSize = true;
        _chkMinTray.Location = new Point(20, 130);
        _chkMinTray.Checked = _host.Cfg.MinimizeToTray;
        card.Controls.Add(_chkMinTray);

        _chkCloseTray.Text = "点击关闭按钮时缩到托盘继续运行";
        _chkCloseTray.AutoSize = true;
        _chkCloseTray.Location = new Point(20, 160);
        _chkCloseTray.Checked = _host.Cfg.CloseToTray;
        card.Controls.Add(_chkCloseTray);

        _chkWarn.Text = "C 盘剩余空间低于";
        _chkWarn.AutoSize = true;
        _chkWarn.Location = new Point(20, 190);
        _chkWarn.Checked = _host.Cfg.TrayLowSpaceWarn;
        card.Controls.Add(_chkWarn);

        _warnGb.Width = 70;
        _warnGb.Minimum = 1;
        _warnGb.Maximum = 200;
        _warnGb.Value = Math.Clamp(_host.Cfg.LowSpaceWarnGB, 1, 200);
        _warnGb.Location = new Point(170, 188);
        card.Controls.Add(_warnGb);

        var gb = Theme.Label("GB 时托盘气泡提醒（每 6 小时最多一次）", true);
        gb.Location = new Point(248, 192);
        card.Controls.Add(gb);

        // 下面几组（开机启动 / 右键菜单 / 数据与日志 / 关于）统一放进竖向流式布局：
        // 原来按绝对坐标排，提示文字一换行就和下一组标题叠在一起（v1.5.14 真机截图实锤），
        // 改成 AutoSize + 自动高度后，换行、缩放、改文案都不用再手算 y 坐标。
        var flow = new FlowLayoutPanel
        {
            Location = new Point(20, 214),
            Size = new Size(860, 10),
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            BackColor = Color.White,
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
        };
        card.Controls.Add(flow);

        // ---- 开机启动（改的是系统登记，勾选即时生效，不用点「保存设置」）----
        var tAuto = Theme.Label("开机启动", false, Theme.Bold9);
        tAuto.Margin = new Padding(0, 0, 0, 4);
        flow.Controls.Add(tAuto);

        _chkAutoStart.Text = "开机自动启动本程序（登录后自动缩到托盘，弹窗拦截与划词翻译照常工作）";
        _chkAutoStart.AutoSize = true;
        _chkAutoStart.Margin = new Padding(0, 0, 0, 2);
        _chkAutoStart.MouseDown += (s, e) => _lastAutoStartMouseDown = DateTime.UtcNow;
        // 键盘空格切换也要算"用户自己按的"，否则会被下面的防误触校验当成异常翻转撤回
        _chkAutoStart.KeyDown += (s, e) => { if (e.KeyCode == Keys.Space) _lastAutoStartMouseDown = DateTime.UtcNow; };
        flow.Controls.Add(_chkAutoStart);

        _chkAutoStart.CheckedChanged += (s, e) =>
        {
            if (_syncing || _host.SyncingAutoStart) return;   // 是界面同步改的，不要反过来再写系统
            // 防误触：只有"刚在这个勾选框上真的按下过鼠标"才认这次变化。
            // 否则（外部注入的点击、窗口刚弹出时鼠标正好落在勾选框上、键盘误触）一律撤回，
            // 宁可不开启，也绝不让程序在用户没打算开的时候往系统里写启动项。
            if ((DateTime.UtcNow - _lastAutoStartMouseDown).TotalMilliseconds > 1500 || !_chkAutoStart.Visible || !Visible)
            {
                _syncing = true;
                try { _chkAutoStart.Checked = !_chkAutoStart.Checked; } finally { _syncing = false; }
                Log.Warn("[自启] 勾选变化不是来自勾选框上的真实点击，已撤回，未改动系统设置");
                return;
            }
            var want = _chkAutoStart.Checked;
            var ok = _host.SetAutoStart(want, out var msg);
            if (!ok)
            {
                MessageBox.Show(this, msg, "开机自动启动", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            _phase.Text = want ? "已开启开机自启" : "已关闭开机自启";
            _host.SetStatus(want ? "已开启开机自动启动" : "已关闭开机自动启动");
        };

        _btnAutoFix = Theme.GhostButton("重新登记", 92, 26);
        _btnAutoFix.Margin = new Padding(0, 0, 0, 4);
        _btnAutoFix.Visible = false;
        _btnAutoFix.Click += (s, e) =>
        {
            var ok = _host.SetAutoStart(true, out var msg);
            if (!ok) MessageBox.Show(this, msg, "开机自动启动", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            else
            {
                _phase.Text = "已重新登记";
                _host.SetStatus("开机自启动已重新登记为当前程序位置");
            }
        };
        flow.Controls.Add(_btnAutoFix);

        _autoInfo.AutoSize = true;
        _autoInfo.MaximumSize = new Size(860, 0);
        _autoInfo.Font = Theme.Small;
        _autoInfo.ForeColor = Theme.SubText;
        _autoInfo.Margin = new Padding(0, 0, 0, 8);
        _autoInfo.BackColor = Color.White;
        flow.Controls.Add(_autoInfo);

        var t3 = Theme.Label("资源管理器右键菜单", false, Theme.Bold9);
        t3.Margin = new Padding(0, 0, 0, 4);
        flow.Controls.Add(t3);

        _chkShellUnlock.Text = "运行时在文件/文件夹右键菜单加「解除占用」（退出即移除）";
        _chkShellUnlock.AutoSize = true;
        _chkShellUnlock.Margin = new Padding(0, 0, 0, 6);
        _chkShellUnlock.Checked = _host.Cfg.ShellUnlockMenu;
        flow.Controls.Add(_chkShellUnlock);

        var t4 = Theme.Label("排除名单（永不清理 / 永不迁移）", false, Theme.Bold9);
        t4.Margin = new Padding(0, 0, 0, 4);
        flow.Controls.Add(t4);

        // 排除名单是"通用规则会扫到，但我要留一手"的出口：清除/迁移/空间分析三处都会照着它跳过
        var excludeRow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Margin = new Padding(0, 0, 0, 6),
            BackColor = Color.White
        };
        flow.Controls.Add(excludeRow);

        var btnExclude = Theme.GhostButton("管理排除名单…", 136, 30);
        btnExclude.Margin = new Padding(0, 0, 10, 0);
        btnExclude.Click += (s, e) =>
        {
            using var dlg = new ExcludeDialog();
            dlg.ShowDialog(this);
            RefreshExcludeInfo();
            _host.SetStatus("排除名单已更新，下次扫描/清理即生效");
        };
        excludeRow.Controls.Add(btnExclude);

        _excludeInfo.AutoSize = true;
        _excludeInfo.Font = Theme.Small;
        _excludeInfo.ForeColor = Theme.SubText;
        _excludeInfo.Margin = new Padding(0, 8, 0, 0);
        _excludeInfo.BackColor = Color.White;
        excludeRow.Controls.Add(_excludeInfo);
        RefreshExcludeInfo();

        var t5 = Theme.Label("数据与日志", false, Theme.Bold9);
        t5.Margin = new Padding(0, 0, 0, 4);
        flow.Controls.Add(t5);

        var dataRow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Margin = new Padding(0, 0, 0, 6),
            BackColor = Color.White
        };
        flow.Controls.Add(dataRow);

        var btnLogDir = Theme.GhostButton("打开日志目录", 116, 30);
        btnLogDir.Margin = new Padding(0, 0, 10, 0);
        btnLogDir.Click += (s, e) => OpenDir(Log.Dir);
        dataRow.Controls.Add(btnLogDir);

        var btnCfgDir = Theme.GhostButton("打开配置目录", 116, 30);
        btnCfgDir.Margin = new Padding(0, 0, 10, 0);
        btnCfgDir.Click += (s, e) => OpenDir(AppConfig.Dir);
        dataRow.Controls.Add(btnCfgDir);

        var btnRegDir = Theme.GhostButton("注册表备份目录", 126, 30);
        btnRegDir.Margin = Padding.Empty;
        btnRegDir.Click += (s, e) => OpenDir(Path.Combine(AppConfig.Dir, "regbackup"));
        dataRow.Controls.Add(btnRegDir);

        var saveRow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Margin = new Padding(0, 0, 0, 6),
            BackColor = Color.White
        };
        flow.Controls.Add(saveRow);

        var btnSave = Theme.PrimaryButton("保存设置", 116, 34);
        btnSave.Margin = new Padding(0, 0, 10, 0);
        btnSave.Click += (s, e) => SaveSettings();
        saveRow.Controls.Add(btnSave);

        var btnHelp = Theme.GhostButton("帮助 / 关于（README）", 176, 34);
        btnHelp.Margin = new Padding(0, 0, 12, 0);
        btnHelp.Click += (s, e) => _host.OpenHelp();
        saveRow.Controls.Add(btnHelp);

        _phase.AutoSize = true;
        _phase.Font = Theme.Small;
        _phase.ForeColor = Theme.Ok;
        _phase.Margin = new Padding(0, 8, 0, 0);
        _phase.BackColor = Color.White;
        saveRow.Controls.Add(_phase);

        var about = Theme.Label($"{AppInfo.Name}　{AppInfo.VersionTag}　·　垃圾清理、C 盘大文件/软件迁移、卸载残留、启动项、右键菜单、网络修复、重复文件、弹窗拦截、划词翻译", true);
        about.MaximumSize = new Size(860, 0);
        about.Margin = new Padding(0, 2, 0, 2);
        about.BackColor = Color.White;
        flow.Controls.Add(about);

        var about2 = Theme.Label($"程序位置：{AppInfo.ExeDir}", true);
        about2.MaximumSize = new Size(860, 0);
        about2.Margin = new Padding(0, 0, 0, 2);
        about2.BackColor = Color.White;
        flow.Controls.Add(about2);

        var about3 = Theme.Label("所有删除/禁用操作都有日志（见日志目录），注册表改动会先导出 .reg 备份。按 F1 可随时查看帮助。", true);
        about3.MaximumSize = new Size(860, 0);
        about3.Margin = new Padding(0, 0, 0, 0);
        about3.BackColor = Color.White;
        flow.Controls.Add(about3);

        // 窗口缩放时同步换行宽度（否则 AutoSize 标签会按固定 860 宽度换行，窄窗口下被裁掉）
        var wrapLabels = new Control[] { _autoInfo, about, about2, about3 };
        flow.Resize += (s, e) =>
        {
            int w = Math.Max(200, flow.ClientSize.Width - 8);
            foreach (var lb in wrapLabels) lb.MaximumSize = new Size(w, 0);
        };

        // 卡片随内容长高，超出一屏就由外层 AutoScroll 出滚动条
        flow.SizeChanged += (s, e) =>
        {
            int need = flow.Bottom + 24;
            if (card.Height < need) card.Height = need;
        };

        scroll.Controls.Add(card);
        root.Controls.Add(scroll, 0, 1);

        var foot = Theme.Label("建议：迁移前先关闭相关程序；迁移后用几天确认软件正常，再考虑清理旧备份。", true);
        root.Controls.Add(foot, 0, 2);

        Controls.Add(root);

        // 复选框文字"重影"修复：
        // 这几个勾选框的 Font 原来是从窗体继承来的，本机实测截图能看到文字被重复画一遍、上下错开几像素；
        // 弹窗拦截页那几个清晰的勾选框都是"显式给 Font + AutoSize"，照它改。
        foreach (var cb in new Control[] { _chkMinTray, _chkCloseTray, _chkWarn, _chkAutoStart, _chkShellUnlock })
        {
            if (cb is not CheckBox c) continue;
            c.Font = Theme.Text10;
            c.AutoSize = true;
            c.UseVisualStyleBackColor = true;
        }

        SyncAutoStart();
    }

    private readonly Label _excludeInfo = new();

    private void RefreshExcludeInfo()
    {
        _excludeInfo.Text = ExcludeList.Count == 0
            ? "未设置（清理/瘦身按规则全量处理）"
            : $"已排除 {ExcludeList.Count} 条路径，清理跳过、瘦身不列、迁移拒绝";
    }

    /// <summary>把系统里真实的开机自启登记刷到本页（托盘菜单改了也要走这里，保证两处显示一致）。</summary>
    public void SyncAutoStart()
    {
        _syncing = true;
        try
        {
            var st = AutoStart.Query();
            _chkAutoStart.Checked = st.Enabled;
            _autoInfo.Text = AutoStart.Describe(st);
            _autoInfo.ForeColor = !st.Enabled ? Theme.SubText
                : (string.IsNullOrWhiteSpace(st.Problem) ? Theme.Ok : Theme.Danger);
            _btnAutoFix.Visible = st.Enabled;   // 程序挪过位置时，一键重新登记成当前 exe
        }
        catch (Exception ex) { Log.Warn("[自启] 刷新设置页失败：" + ex.Message); }
        finally { _syncing = false; }
    }

    private void SaveSettings()
    {
        var cfg = _host.Cfg;
        cfg.MigrateTarget = _target.Text.Trim();
        cfg.MinimizeToTray = _chkMinTray.Checked;
        cfg.CloseToTray = _chkCloseTray.Checked;
        cfg.TrayLowSpaceWarn = _chkWarn.Checked;
        cfg.LowSpaceWarnGB = (int)_warnGb.Value;

        // 右键菜单开关：立刻按新状态登记/撤销，不用等下次启动
        var wantMenu = _chkShellUnlock.Checked;
        if (wantMenu != cfg.ShellUnlockMenu)
        {
            cfg.ShellUnlockMenu = wantMenu;
            try
            {
                if (wantMenu)
                {
                    var exe = Environment.ProcessPath ?? "";
                    if (ShellMenu.Register(exe, out var err)) _phase.Text = "已保存，右键菜单已登记";
                    else _phase.Text = "已保存，但右键菜单登记失败：" + err;
                }
                else
                {
                    if (ShellMenu.Unregister(out var err2)) _phase.Text = "已保存，右键菜单已移除";
                    else _phase.Text = "已保存，但右键菜单移除失败：" + err2;
                }
            }
            catch (Exception ex) { _phase.Text = "已保存，但右键菜单操作异常：" + ex.Message; }
        }

        cfg.Save();
        if (_phase.Text.Length == 0 || _phase.Text == "已保存") _phase.Text = "已保存";
        _host.SetStatus("设置已保存");
    }

    private void OpenDir(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "\"" + dir + "\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "打开目录失败：" + ex.Message, "错误");
        }
    }
}
