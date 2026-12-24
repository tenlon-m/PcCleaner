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
    private readonly NumericUpDown _warnGb = new();
    private readonly Label _phase = new();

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

        var card = new Panel { Dock = DockStyle.Fill, BackColor = Color.White, Padding = new Padding(20) };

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

        var t3 = Theme.Label("数据与日志", false, Theme.Bold9);
        t3.Location = new Point(20, 238);
        card.Controls.Add(t3);

        var btnLogDir = Theme.GhostButton("打开日志目录", 116, 30);
        btnLogDir.Location = new Point(20, 268);
        btnLogDir.Click += (s, e) => OpenDir(Log.Dir);
        card.Controls.Add(btnLogDir);

        var btnCfgDir = Theme.GhostButton("打开配置目录", 116, 30);
        btnCfgDir.Location = new Point(146, 268);
        btnCfgDir.Click += (s, e) => OpenDir(AppConfig.Dir);
        card.Controls.Add(btnCfgDir);

        var btnRegDir = Theme.GhostButton("注册表备份目录", 126, 30);
        btnRegDir.Location = new Point(272, 268);
        btnRegDir.Click += (s, e) => OpenDir(Path.Combine(AppConfig.Dir, "regbackup"));
        card.Controls.Add(btnRegDir);

        var btnSave = Theme.PrimaryButton("保存设置", 116, 34);
        btnSave.Location = new Point(20, 316);
        btnSave.Click += (s, e) => SaveSettings();
        card.Controls.Add(btnSave);

        var btnHelp = Theme.GhostButton("帮助 / 关于（README）", 176, 34);
        btnHelp.Location = new Point(146, 316);
        btnHelp.Click += (s, e) => _host.OpenHelp();
        card.Controls.Add(btnHelp);

        _phase.AutoSize = true;
        _phase.Font = Theme.Small;
        _phase.ForeColor = Theme.Ok;
        _phase.Location = new Point(340, 324);
        card.Controls.Add(_phase);

        var about = Theme.Label($"{AppInfo.Name}　{AppInfo.VersionTag}　·　垃圾清理、C 盘大文件/软件迁移、卸载残留、启动项、右键菜单、网络修复、重复文件、弹窗拦截、划词翻译", true);
        about.Location = new Point(20, 372);
        card.Controls.Add(about);

        var about2 = Theme.Label($"程序位置：{AppInfo.ExeDir}", true);
        about2.Location = new Point(20, 398);
        card.Controls.Add(about2);

        var about3 = Theme.Label("所有删除/禁用操作都有日志（见日志目录），注册表改动会先导出 .reg 备份。按 F1 可随时查看帮助。", true);
        about3.Location = new Point(20, 420);
        card.Controls.Add(about3);

        root.Controls.Add(card, 0, 1);

        var foot = Theme.Label("建议：迁移前先关闭相关程序；迁移后用几天确认软件正常，再考虑清理旧备份。", true);
        root.Controls.Add(foot, 0, 2);

        Controls.Add(root);
    }

    private void SaveSettings()
    {
        var cfg = _host.Cfg;
        cfg.MigrateTarget = _target.Text.Trim();
        cfg.MinimizeToTray = _chkMinTray.Checked;
        cfg.CloseToTray = _chkCloseTray.Checked;
        cfg.TrayLowSpaceWarn = _chkWarn.Checked;
        cfg.LowSpaceWarnGB = (int)_warnGb.Value;
        cfg.Save();
        _phase.Text = "已保存";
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
