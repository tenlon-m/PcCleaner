using System.Windows.Forms;
using PcCleaner.Core;
using PcCleaner.Migrate;
using PcCleaner.Popup;
using PcCleaner.Translate;

namespace PcCleaner.UI;

public sealed class MainForm : Form
{
    public AppConfig Cfg { get; private set; }
    public DiskBar Disk { get; } = new();
    public PopupBlocker Blocker { get; } = new();
    public Translator Translator { get; } = new();
    public MigrationStore Migrations { get; set; }

    private readonly Panel _content = new();
    private readonly Label _statusLabel = new();
    private readonly Button _btnCancelJob = new();
    private readonly List<Button> _navButtons = new();
    private readonly List<UserControl> _pages = new();
    private readonly System.Windows.Forms.Timer _statusTimer = new();
    private readonly System.Windows.Forms.Timer _spaceTimer = new();

    private JunkPage _junkPage;
    private MigratePage _migratePage;
    private UninstallPage _uninstallPage;
    private StartupPage _startupPage;
    private ContextMenuPage _ctxMenuPage;
    private NetworkPage _networkPage;
    private DuplicatePage _duplicatePage;
    private PopupPage _popupPage;
    private TranslatePage _translatePage;
    private SettingsPage _settingsPage;

    private NotifyIcon _tray;
    private ToolStripMenuItem _trayPopupItem;
    private ToolStripMenuItem _trayTranslateItem;
    private ToolStripMenuItem _trayAutoStartItem;
    private TranslatePopupForm _translatePopup;
    private DateTime _lastSpaceWarn = DateTime.MinValue;
    private bool _allowClose;
    private int _hotkeyId = 1;
    private bool _hotkeyRegistered;
    private IntPtr _mouseHook = IntPtr.Zero;
    private Native.LowLevelMouseProc _mouseProc;
    private bool _translating;
    private long _lastStreamTick;

    /// <summary>由命令行 --minimized 置位：开机自启时不弹主界面，直接缩到托盘。</summary>
    public static bool StartMinimized;

    /// <summary>防止托盘勾选与设置页勾选互相触发（对勾同步时置位）。</summary>
    public bool SyncingAutoStart { get; private set; }

    public MainForm()
    {
        Cfg = AppConfig.Load();
        Migrations = MigrationStore.Load();
        MigrateTranslateDefaults();

        BuildUi();
        BuildTray();

        Load += (s, e) => { RefreshDiskInfo(); ShowPage(GetStartPage()); };
        Shown += (s, e) =>
        {
            ApplyTranslationSettings(); ApplyPopupSettings();
            SyncAutoStartUi();

            // 开机自启（计划任务带的 --minimized）：登录后直接待在托盘，不弹主界面
            if (StartMinimized)
            {
                StartMinimized = false;
                BeginInvoke(new Action(() => HideToTray(true)));
            }
        };

        FormClosing += OnFormClosing;
        Resize += OnResized;

        KeyPreview = true;
        KeyDown += (s, e) =>
        {
            if (e.KeyCode == Keys.F1) { e.Handled = true; OpenHelp(); }
        };

        _statusTimer.Interval = 8000;
        _statusTimer.Tick += (s, e) => { _statusTimer.Stop(); SetDefaultStatus(); };

        _spaceTimer.Interval = 10 * 60 * 1000;
        _spaceTimer.Tick += OnSpaceTick;
        _spaceTimer.Start();

        // 任务开始/结束时同步状态栏，让用户在任何页面都能看到「谁在跑」
        TaskHub.Started += job => SetStatus("正在执行：" + job.Title + "（可继续浏览其他模块，改动类操作要等它结束）");
        TaskHub.Finished += job => UpdateJobUi();

        SetDefaultStatus();
    }

    // ---------------- 界面 ----------------
    /// <summary>
    /// 只要程序目录里带了内置模型，老配置里的“本地 Ollama”就切到“内置本地模型”：
    /// 免安装、不依赖本机 Ollama，拷到别的电脑也能直接用（用户随时可以在下拉里换回 Ollama）。
    /// </summary>
    private void MigrateTranslateDefaults()
    {
        try
        {
            if (!LocalGgufEngine.HasModel) return;

            var stale = string.IsNullOrWhiteSpace(Cfg.TranslateEngine) || Cfg.TranslateEngine == "local-ollama";
            if (!stale) return;

            var path = LocalGgufEngine.ResolvePath(Cfg.GgufModel);
            if (path == null) return;

            Cfg.TranslateEngine = "local-gguf";
            Cfg.GgufModel = Path.GetFileName(path);
            Cfg.Save();
            Log.Info("[翻译] 已自动切换到内置本地模型：" + Cfg.GgufModel);
        }
        catch (Exception ex) { Log.Warn("迁移翻译配置失败：" + ex.Message); }
    }

    private void BuildUi()
    {
        Text = AppInfo.Name + "　" + AppInfo.VersionTag;
        ClientSize = new Size(1180, 750);
        MinimumSize = new Size(1020, 680);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Theme.Bg;
        Font = Theme.Text9;
        Icon = AppIcon.Get();

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 2,
            BackColor = Theme.Bg,
            Margin = new Padding(0),
            Padding = new Padding(0)
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 178f));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 108f));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        var header = BuildHeader();
        root.Controls.Add(header, 0, 0);
        root.SetColumnSpan(header, 2);

        var nav = BuildNav();
        root.Controls.Add(nav, 0, 1);

        var right = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Theme.Bg,
            Margin = new Padding(0)
        };
        right.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        right.RowStyles.Add(new RowStyle(SizeType.Absolute, 28f));

        _content.Dock = DockStyle.Fill;
        _content.BackColor = Theme.Bg;
        _content.Padding = new Padding(16, 12, 16, 8);
        right.Controls.Add(_content, 0, 0);

        var statusPanel = new Panel { Dock = DockStyle.Fill, BackColor = Color.White };
        _statusLabel.AutoSize = true;
        _statusLabel.Font = Theme.Small;
        _statusLabel.ForeColor = Theme.SubText;
        _statusLabel.Location = new Point(16, 6);
        statusPanel.Controls.Add(_statusLabel);

        // 有长任务在跑时，这里给一个「取消」入口（否则用户只能干等，像卡死一样）
        _btnCancelJob.Text = "取消当前任务";
        _btnCancelJob.FlatStyle = FlatStyle.Flat;
        _btnCancelJob.FlatAppearance.BorderSize = 1;
        _btnCancelJob.FlatAppearance.BorderColor = Color.FromArgb(214, 222, 234);
        _btnCancelJob.BackColor = Color.White;
        _btnCancelJob.ForeColor = Theme.Danger;
        _btnCancelJob.Font = Theme.Small;
        _btnCancelJob.Size = new Size(104, 22);
        _btnCancelJob.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        _btnCancelJob.Cursor = Cursors.Hand;
        _btnCancelJob.Visible = false;
        _btnCancelJob.Click += (s, e) =>
        {
            if (TaskHub.CancelCurrent()) SetStatus("已请求取消，正在收尾（不会再继续删/改）…");
            else UpdateJobUi();
        };
        statusPanel.Controls.Add(_btnCancelJob);
        statusPanel.Resize += (s, e) => _btnCancelJob.Left = statusPanel.ClientSize.Width - _btnCancelJob.Width - 12;

        right.Controls.Add(statusPanel, 0, 1);

        root.Controls.Add(right, 1, 1);
        Controls.Add(root);
    }

    private Panel BuildHeader()
    {
        var header = new Panel { Dock = DockStyle.Fill, BackColor = Theme.NavBg, Padding = new Padding(22, 16, 22, 12) };

        var title = new Label
        {
            Text = AppInfo.Name,
            Font = Theme.Big15,
            ForeColor = Color.White,
            AutoSize = true,
            BackColor = Color.Transparent,
            Location = new Point(20, 18)
        };

        // 版本号跟着 csproj 走，改版本不用再翻界面代码
        var ver = new Label
        {
            Text = AppInfo.VersionTag,
            Font = Theme.Small,
            ForeColor = Color.FromArgb(196, 208, 228),
            AutoSize = true,
            BackColor = Color.Transparent,
            Location = new Point(20, 22)
        };

        var btnHelp = new Button
        {
            Text = "帮助 (F1)",
            FlatStyle = FlatStyle.Flat,
            Font = Theme.Small,
            ForeColor = Color.FromArgb(206, 216, 232),
            BackColor = Color.Transparent,
            Size = new Size(84, 24),
            Cursor = Cursors.Hand
        };
        btnHelp.FlatAppearance.BorderColor = Color.FromArgb(88, 104, 132);
        btnHelp.FlatAppearance.BorderSize = 1;
        btnHelp.FlatAppearance.MouseOverBackColor = Theme.NavHover;
        btnHelp.Click += (s, e) => OpenHelp();

        var sub = new Label
        {
            Text = "垃圾清理 · C 盘瘦身 · 程序卸载与残留 · 启动项 · 右键菜单 · 网络修复 · 重复文件 · 弹窗拦截 · 划词翻译",
            Font = Theme.Small,
            ForeColor = Color.FromArgb(168, 182, 205),
            AutoSize = true,
            BackColor = Color.Transparent,
            Location = new Point(22, 50)
        };

        var hint = new Label
        {
            Text = "迁移原理：复制到目标盘 → 校验 → 原位置建立 NTFS 目录联结，软件仍按 C:\\ 原路径访问",
            Font = Theme.Small,
            ForeColor = Color.FromArgb(130, 146, 172),
            AutoSize = true,
            BackColor = Color.Transparent,
            Location = new Point(22, 74)
        };

        Disk.Width = 400;
        Disk.Height = 62;
        Disk.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        Disk.Location = new Point(header.Width - 420, 20);

        // 版本号紧跟在标题后面，帮助按钮紧挨着磁盘条左侧
        title.SizeChanged += (s, e) => ver.Location = new Point(title.Right + 8, 24);
        header.Resize += (s, e) =>
        {
            Disk.Left = Math.Max(560, header.Width - 420);
            btnHelp.Left = Math.Max(420, Disk.Left - btnHelp.Width - 12);
            btnHelp.Top = 26;
        };
        btnHelp.Left = 640;
        btnHelp.Top = 26;

        header.Controls.Add(title);
        header.Controls.Add(ver);
        header.Controls.Add(btnHelp);
        header.Controls.Add(sub);
        header.Controls.Add(hint);
        header.Controls.Add(Disk);
        return header;
    }

    private Panel BuildNav()
    {
        var nav = new Panel { Dock = DockStyle.Fill, BackColor = Theme.NavBg, Padding = new Padding(0, 8, 0, 8) };

        _junkPage = new JunkPage(this);
        _migratePage = new MigratePage(this);
        _uninstallPage = new UninstallPage(this);
        _startupPage = new StartupPage(this);
        _ctxMenuPage = new ContextMenuPage(this);
        _networkPage = new NetworkPage(this);
        _duplicatePage = new DuplicatePage(this);
        _popupPage = new PopupPage(this);
        _translatePage = new TranslatePage(this);
        _settingsPage = new SettingsPage(this);

        _pages.AddRange(new UserControl[]
        {
            _junkPage, _migratePage, _uninstallPage, _startupPage, _ctxMenuPage,
            _networkPage, _duplicatePage, _popupPage, _translatePage, _settingsPage
        });
        foreach (var page in _pages)
        {
            page.Dock = DockStyle.Fill;
            page.Visible = false;
            _content.Controls.Add(page);
        }

        var items = new[] { "垃圾清理", "C 盘瘦身", "程序卸载与残留", "开机启动项", "右键菜单", "网络修复", "重复文件", "弹窗拦截", "划词翻译", "设置" };
        for (int i = 0; i < items.Length; i++)
        {
            int index = i;
            var btn = new Button
            {
                Text = "　" + items[i],
                Width = 178,
                Height = 40,
                FlatStyle = FlatStyle.Flat,
                TextAlign = ContentAlignment.MiddleLeft,
                Font = Theme.Text10,
                ForeColor = Color.FromArgb(206, 216, 232),
                BackColor = Color.Transparent,
                Cursor = Cursors.Hand,
                Top = 6 + i * 42,
                Left = 0
            };
            btn.FlatAppearance.BorderSize = 0;
            btn.FlatAppearance.MouseOverBackColor = Theme.NavHover;
            btn.Click += (s, e) => ShowPage(index);
            nav.Controls.Add(btn);
            _navButtons.Add(btn);
        }

        // 导航底部固定一个「帮助 / 关于」，不随页面滚动，任何页面都能打开 README
        var btnAbout = new Button
        {
            Text = "　帮助 / 关于",
            Width = 178,
            Height = 38,
            FlatStyle = FlatStyle.Flat,
            TextAlign = ContentAlignment.MiddleLeft,
            Font = Theme.Text9,
            ForeColor = Color.FromArgb(168, 182, 205),
            BackColor = Color.Transparent,
            Cursor = Cursors.Hand,
            Left = 0
        };
        btnAbout.FlatAppearance.BorderSize = 0;
        btnAbout.FlatAppearance.MouseOverBackColor = Theme.NavHover;
        btnAbout.Click += (s, e) => OpenHelp();
        btnAbout.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
        nav.Controls.Add(btnAbout);
        nav.Resize += (s, e) => btnAbout.Top = Math.Max(6 + items.Length * 42 + 10, nav.ClientSize.Height - btnAbout.Height - 10);

        return nav;
    }

    /// <summary>打开帮助（内嵌 README.md）。F1、标题栏按钮、导航底部按钮共用。</summary>
    public void OpenHelp() => HelpForm.ShowHelp(this);

    public void ShowPage(int index)
    {
        if (index < 0 || index >= _pages.Count) return;
        for (int i = 0; i < _pages.Count; i++)
        {
            _pages[i].Visible = i == index;
            _navButtons[i].BackColor = i == index ? Theme.Primary : Color.Transparent;
            _navButtons[i].ForeColor = i == index ? Color.White : Color.FromArgb(206, 216, 232);
        }

        if (index == 1) _migratePage.RefreshLists();
        if (index == 3) _startupPage.Refresh_();
        if (index == 4) _ctxMenuPage.Refresh_();
        if (index == 5) _networkPage.ReloadSummary();

        // 切页面时清掉上一页留下的统计话术（否则站在设置页还显示「共 8 项（已启用 8…）」，看着像状态没更新）
        if (TaskHub.Current == null) SetDefaultStatus();
    }

    /// <summary>启动页：默认垃圾清理，调试时可用命令行参数指定（0=清理 1=瘦身 2=程序卸载与残留 3=启动项 4=右键菜单 5=网络 6=重复文件 7=弹窗 8=翻译 9=设置）。</summary>
    private static int GetStartPage()
    {
        try
        {
            var args = Environment.GetCommandLineArgs();
            if (args.Length > 1 && int.TryParse(args[1], out var page) && page >= 0 && page <= 9) return page;
        }
        catch { }
        return 0;
    }

    // ---------------- 托盘 ----------------
    private void BuildTray()
    {
        _tray = new NotifyIcon
        {
            Icon = AppIcon.Small(),
            Text = "电脑清理与 C 盘瘦身",
            Visible = true
        };

        var menu = new ContextMenuStrip { Font = Theme.Text9 };
        menu.Items.Add("打开主界面", null, (s, e) => RestoreFromTray());
        menu.Items.Add("立即扫描垃圾", null, async (s, e) => { RestoreFromTray(); ShowPage(0); await _junkPage.ScanAsync(); });
        menu.Items.Add("C 盘瘦身扫描", null, async (s, e) => { RestoreFromTray(); ShowPage(1); await _migratePage.ScanAsync(); });
        menu.Items.Add(new ToolStripSeparator());

        _trayPopupItem = new ToolStripMenuItem("弹窗拦截") { CheckOnClick = true, Checked = Cfg.PopupBlockEnabled };
        _trayPopupItem.Click += (s, e) =>
        {
            Cfg.PopupBlockEnabled = _trayPopupItem.Checked;
            Cfg.Save();
            ApplyPopupSettings();
            _popupPage.SyncFromConfig();
            SetStatus(Cfg.PopupBlockEnabled ? "弹窗拦截已开启（" + (Cfg.PopupMode == "block" ? "拦截模式" : "观察模式") + "）" : "弹窗拦截已关闭");
        };
        menu.Items.Add(_trayPopupItem);

        _trayTranslateItem = new ToolStripMenuItem("划词翻译") { CheckOnClick = true, Checked = Cfg.TranslateEnabled };
        _trayTranslateItem.Click += (s, e) =>
        {
            Cfg.TranslateEnabled = _trayTranslateItem.Checked;
            Cfg.Save();
            ApplyTranslationSettings();
            _translatePage.SyncFromConfig();
            SetStatus(Cfg.TranslateEnabled ? "划词翻译已开启，热键 " + Cfg.Hotkey : "划词翻译已关闭");
        };
        menu.Items.Add(_trayTranslateItem);

        // 开机自启：勾上就登记计划任务（免 UAC），取消就删掉；与「设置」页的勾选框同一份状态
        _trayAutoStartItem = new ToolStripMenuItem("开机自动启动") { CheckOnClick = true, Checked = AutoStart.IsEnabled() };
        _trayAutoStartItem.ToolTipText = "登录 Windows 后自动在托盘运行（计划任务方式不弹 UAC）";
        _trayAutoStartItem.Click += (s, e) =>
        {
            if (SyncingAutoStart) return;
            var want = _trayAutoStartItem.Checked;
            var ok = SetAutoStart(want, out var msg);
            SyncAutoStartUi();
            if (!ok) MessageBox.Show(Visible ? this : null, msg, "开机自动启动", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            else SetStatus(want ? "已开启开机自动启动" : "已关闭开机自动启动");
        };
        menu.Items.Add(_trayAutoStartItem);

        menu.Items.Add("清空回收站（所有本地磁盘）", null, async (s, e) =>
        {
            IWin32Window owner = Visible ? this : null;
            var drives = DriveInfo.GetDrives()
                .Where(d => d.IsReady && d.DriveType == DriveType.Fixed && d.Name.Length >= 2)
                .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            // 资源管理器的「回收站」是所有磁盘合并显示，这里按盘统计，避免"说已清空、那边还有一堆"
            var pending = new List<(string Root, string Name, long Count, long Size)>();
            foreach (var d in drives)
            {
                var root = d.RootDirectory.FullName;
                var (qSize, qCount) = Native.QueryRecycleBin(root);
                if (qCount > 0) pending.Add((root, d.Name, qCount, qSize));
            }

            if (pending.Count == 0)
            {
                MessageBox.Show(owner, "所有本地磁盘的回收站都是空的。", "清空回收站");
                return;
            }

            long totalItems = pending.Sum(p => p.Count);
            long totalSize = pending.Sum(p => p.Size);
            var detail = string.Join("\n", pending.Select(p => $"· {p.Name}　{p.Count} 项，约 {Fmt.Size(p.Size)}"));
            var r = MessageBox.Show(owner,
                $"将清空以下磁盘的回收站（合计 {totalItems} 项，约 {Fmt.Size(totalSize)}）：\n\n{detail}\n\n" +
                "清空后无法恢复（不进回收站）。若里面有还想留着的东西，请先打开回收站还原。\n\n确定继续？",
                "清空回收站", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
            if (r != DialogResult.OK) return;

            SetStatus("正在清空回收站…");
            var lines = new List<string>();
            var leftovers = new List<string>();
            foreach (var p in pending)
            {
                var before = p;
                var ok = await Task.Run(() => Native.EmptyRecycleBin(before.Root));
                var (leftSize, leftCount) = Native.QueryRecycleBin(before.Root);
                if (!ok && leftCount >= before.Count)
                    lines.Add($"{before.Name} 清空失败（可能有文件被占用）");
                else if (leftCount > 0)
                {
                    lines.Add($"{before.Name} 部分清空：原 {before.Count} 项，仍剩 {leftCount} 项");
                    leftovers.Add(before.Name);
                }
                else
                    lines.Add($"{before.Name} 已清空 {before.Count} 项，释放约 {Fmt.Size(before.Size)}");

                Log.Info($"[回收站] {before.Name} 清理前 {before.Count} 项 / {Fmt.Size(before.Size)}，清理后剩 {leftCount} 项");
            }

            RefreshDiskInfo();
            SetStatus(leftovers.Count == 0 ? "回收站已清空（所有本地磁盘）" : "回收站已清理，部分项目被占用未删除");

            if (!Visible)
            {
                _tray.ShowBalloonTip(3000, leftovers.Count == 0 ? "回收站已清空" : "回收站已清理",
                    $"共 {totalItems} 项，约 {Fmt.Size(totalSize)}" + (leftovers.Count == 0 ? "" : "；" + string.Join("、", leftovers) + " 有残留"),
                    ToolTipIcon.Info);
            }
            else
            {
                MessageBox.Show(this,
                    string.Join("\n", lines) +
                    (leftovers.Count > 0
                        ? "\n\n剩余项目正在被程序占用，关闭相关程序后再点一次即可。"
                        : "\n\n资源管理器里的回收站现在应为空；若仍显示条目，按 F5 刷新。"),
                    "清空回收站", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        });

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出", null, (s, e) => { _allowClose = true; Close(); });

        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (s, e) => RestoreFromTray();
    }

    private void HideToTray(bool silent = false)
    {
        Hide();
        ShowInTaskbar = false;
        if (!silent)
            _tray.ShowBalloonTip(2500, "仍在后台运行", "弹窗拦截与划词翻译继续工作，双击托盘图标可重新打开。", ToolTipIcon.Info);
    }

    // ---------------- 开机自启 ----------------

    /// <summary>托盘菜单与设置页共用的开关入口：改系统登记，然后把两处对勾刷成同一状态。</summary>
    public bool SetAutoStart(bool on, out string message)
    {
        bool ok;
        try
        {
            ok = on ? AutoStart.Enable(out message) : AutoStart.Disable(out message);
        }
        catch (Exception ex)
        {
            message = "设置开机自动启动失败：" + ex.Message;
            Log.Error("[自启] 未捕获异常", ex);
            ok = false;
        }

        SyncAutoStartUi();
        return ok;
    }

    /// <summary>把系统里的真实状态刷到托盘菜单项和设置页勾选框（不触发它们的 Click）。</summary>
    public void SyncAutoStartUi()
    {
        SyncingAutoStart = true;
        try
        {
            var st = AutoStart.Query();
            if (_trayAutoStartItem != null && !_trayAutoStartItem.IsDisposed)
            {
                _trayAutoStartItem.Checked = st.Enabled;
                _trayAutoStartItem.ToolTipText = AutoStart.Describe(st);
            }
            _settingsPage?.SyncAutoStart();
        }
        catch (Exception ex) { Log.Warn("[自启] 同步界面失败：" + ex.Message); }
        finally { SyncingAutoStart = false; }
    }

    private void RestoreFromTray()
    {
        ShowInTaskbar = true;
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();
    }

    private void OnResized(object sender, EventArgs e)
    {
        if (WindowState == FormWindowState.Minimized && Cfg.MinimizeToTray) HideToTray();
    }

    private void OnFormClosing(object sender, FormClosingEventArgs e)
    {
        if (!_allowClose && Cfg.CloseToTray && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        try
        {
            if (_hotkeyRegistered) Native.UnregisterHotKey(Handle, _hotkeyId);
            if (_mouseHook != IntPtr.Zero) Native.UnhookWindowsHookEx(_mouseHook);
            Blocker.Stop();
            _tray.Visible = false;
            _tray.Dispose();
            _spaceTimer.Stop();
        }
        catch { }

        Cfg.Save();
        Migrations.Save();
    }

    // ---------------- 设置应用 ----------------
    public void ApplyTranslationSettings()
    {
        ApplyHotkey();
        ApplyMouseHook();
        if (_translatePopup != null && !_translatePopup.IsDisposed)
        {
            _translatePopup.AutoCloseSeconds = Cfg.AutoCloseSeconds;
            _translatePopup.OpacityPercent = Cfg.TranslatePopupOpacity;
        }
    }

    public void ApplyPopupSettings()
    {
        Blocker.Rules = Cfg.PopupRules;
        Blocker.Mode = Cfg.PopupMode;
        Blocker.HeuristicCandidates = Cfg.PopupHeuristicCandidates;

        if (Cfg.PopupBlockEnabled && !Blocker.IsRunning) Blocker.Start();
        if (!Cfg.PopupBlockEnabled && Blocker.IsRunning) Blocker.Stop();
    }

    private void ApplyHotkey()
    {
        try
        {
            if (_hotkeyRegistered)
            {
                Native.UnregisterHotKey(Handle, _hotkeyId);
                _hotkeyRegistered = false;
            }

            if (!Cfg.TranslateEnabled) return;

            if (!HotkeyParser.TryParse(Cfg.Hotkey, out var mods, out var vk))
            {
                SetStatus("热键格式不正确，示例：Ctrl+Alt+D", true);
                return;
            }

            _hotkeyRegistered = Native.RegisterHotKey(Handle, _hotkeyId, mods, vk);
            if (!_hotkeyRegistered) SetStatus("热键被占用，注册失败：" + Cfg.Hotkey, true);
        }
        catch (Exception ex) { Log.Warn("注册热键失败：" + ex.Message); }
    }

    private void ApplyMouseHook()
    {
        try
        {
            if (Cfg.TranslateEnabled && Cfg.MouseMiddleClick)
            {
                if (_mouseHook == IntPtr.Zero)
                {
                    _mouseProc = MouseHookProc;
                    _mouseHook = Native.SetWindowsHookExW(Native.WH_MOUSE_LL, _mouseProc, Native.GetModuleHandleW(null), 0);
                    if (_mouseHook == IntPtr.Zero) Log.Warn("鼠标中键钩子安装失败");
                }
            }
            else if (_mouseHook != IntPtr.Zero)
            {
                Native.UnhookWindowsHookEx(_mouseHook);
                _mouseHook = IntPtr.Zero;
                _mouseProc = null;
            }
        }
        catch (Exception ex) { Log.Warn("安装鼠标钩子失败：" + ex.Message); }
    }

    private IntPtr MouseHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0 && wParam == (IntPtr)Native.WM_MBUTTONUP && !_translating && IsHandleCreated)
            {
                // 用钩子里的坐标，而不是稍后读取的 Cursor.Position，避免用户手一动就偏
                var info = System.Runtime.InteropServices.Marshal.PtrToStructure<Native.MSLLHOOKSTRUCT>(lParam);
                int px = info.pt.X;
                int py = info.pt.Y;
                // 只排除翻译弹窗本身（否则在弹窗里再中键会一直叠弹窗）；本程序其它界面的文字照样可以取词
                if (!IsInsideTranslatePopup(px, py))
                    BeginInvoke(new Action(() => TriggerWordTranslate(new Point(px, py))));
            }
        }
        catch { }
        return Native.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Native.WM_HOTKEY && m.WParam.ToInt32() == _hotkeyId)
        {
            TriggerWordTranslate();
            return;
        }
        base.WndProc(ref m);
    }

    // ---------------- 划词翻译 ----------------
    /// <summary>触发取词翻译。at 为空时用当前鼠标位置；中键触发时传入钩子记录的坐标。</summary>
    public async void TriggerWordTranslate(Point? at = null)
    {
        if (_translating) return;
        if (!Cfg.TranslateEnabled)
        {
            SetStatus("划词翻译当前是关闭状态，可在【划词翻译】页开启", true);
            return;
        }

        _translating = true;
        var pos = at ?? Cursor.Position;
        if (IsInsideTranslatePopup(pos.X, pos.Y))
        {
            _translating = false;
            return;
        }
        try
        {
            SetStatus("正在读取鼠标指针下的文字…");

            // 中键点击后窗口焦点/自动滚动会变，等一小会儿再取更稳
            await Task.Delay(at.HasValue ? 90 : 0);

            GrabResult grab = null;
            try { grab = await Task.Run(() => WordGrabber.GrabAtPoint(pos.X, pos.Y)); }
            catch (Exception ex) { Log.Warn("[取词] 异常：" + ex.Message); }

            string text = grab?.Text;

            // 无障碍接口取不到（游戏、自绘界面、Electron…）时，用屏幕 OCR 再试一次
            if (string.IsNullOrEmpty(text) && Cfg.UseScreenOcr && ScreenOcr.Available)
            {
                SetStatus("界面没开放文字接口，改用屏幕 OCR 识别…");
                try
                {
                    var ocr = await Task.Run(() => ScreenOcr.GrabAtPointAsync(pos.X, pos.Y));
                    if (ocr.Ok) { text = ocr.Text; grab = ocr; }
                    else if (grab != null) Log.Info("[取词] OCR 也未取到：" + ocr.Strategy);
                }
                catch (Exception ex) { Log.Warn("[取词] OCR 异常：" + ex.Message); }
            }

            if (string.IsNullOrEmpty(text) && Cfg.ClipboardFallback)
            {
                SetStatus("指针下没取到文字，尝试读取当前选中的内容…");
                text = await GrabSelectionAsync();
                if (!string.IsNullOrEmpty(text)) grab = new GrabResult { Text = text, Strategy = "剪贴板（当前选中）" };
            }

            if (string.IsNullOrEmpty(text))
            {
                var reason = grab?.Strategy ?? "未知原因";
                ShowTranslatePopup("没有取到文字",
                    "取词失败：" + reason + "\n\n可以这样做：\n· 把鼠标停在单词上再按热键\n· 先在网页/文档里选中文字，再按热键或中键\n· 部分软件（游戏、自绘界面）不开放文字接口，只能选中后翻译", pos);
                SetStatus("取词失败：" + reason, true);
                Log.Warn($"[取词] 失败（{pos.X},{pos.Y}）：{reason}");
                return;
            }

            Log.Info($"[取词] 命中（{grab.Strategy}）：{text}");
            ShowTranslatePopup(text, "翻译中…", pos);
            SetStatus("正在翻译：" + (text.Length > 24 ? text.Substring(0, 24) + "…" : text));

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var result = await Translator.TranslateAsync(text, Cfg, CancellationToken.None, partial =>
            {
                // 流式结果从后台线程来，节流后再刷到弹窗
                if (IsDisposed) return;
                var now = Environment.TickCount64;
                if (now - _lastStreamTick < 90) return;
                _lastStreamTick = now;
                try { BeginInvoke(new Action(() => _translatePopup?.UpdateStreaming(partial))); } catch { }
            });

            if (result.Ok)
            {
                var prov = result.FromCache
                    ? result.Provider + " · 缓存"
                    : result.Provider + " · " + sw.Elapsed.TotalSeconds.ToString("0.0") + " 秒";
                ShowTranslatePopup(text, result.Text, pos, prov);
                SetStatus("翻译完成（" + prov + "）");
            }
            else
            {
                ShowTranslatePopup(text, "翻译失败：" + result.Error, pos, result.Provider);
                SetStatus("翻译失败：" + result.Error, true);
            }
        }
        catch (Exception ex)
        {
            Log.Error("划词翻译异常", ex);
            SetStatus("划词翻译异常：" + ex.Message, true);
        }
        finally
        {
            _translating = false;
        }
    }

    /// <summary>取词回退：模拟 Ctrl+C 读取选中文字，然后恢复剪贴板。</summary>
    private async Task<string> GrabSelectionAsync()
    {
        string old = null;
        try { if (Clipboard.ContainsText()) old = Clipboard.GetText(); } catch { }
        try { Clipboard.Clear(); } catch { return null; }

        Native.SendCtrlC();
        await Task.Delay(220);

        string selected = null;
        try { if (Clipboard.ContainsText()) selected = WordGrabber.Clean(Clipboard.GetText()); } catch { }

        if (!string.IsNullOrEmpty(old))
        {
            try { Clipboard.SetText(old); } catch { }
        }
        return selected;
    }

    /// <summary>指针是否落在翻译弹窗上（弹窗内不再触发取词，避免叠弹窗）。</summary>
    private bool IsInsideTranslatePopup(int x, int y)
    {
        try
        {
            if (_translatePopup == null || _translatePopup.IsDisposed || !_translatePopup.Visible) return false;
            return Native.IsPointInside(_translatePopup.Handle, x, y);
        }
        catch { return false; }
    }

    private void ShowTranslatePopup(string source, string translation, Point pos, string provider = null)
    {
        if (_translatePopup == null || _translatePopup.IsDisposed)
        {
            _translatePopup = new TranslatePopupForm();
            _translatePopup.AutoCloseSeconds = Cfg.AutoCloseSeconds;
        }
        _translatePopup.AutoCloseSeconds = Cfg.AutoCloseSeconds;
        _translatePopup.OpacityPercent = Cfg.TranslatePopupOpacity;
        _translatePopup.ShowResult(source, translation, pos, provider);
    }

    // ---------------- 磁盘信息 ----------------
    public void RefreshDiskInfo()
    {
        try
        {
            var drive = new DriveInfo("C");
            Disk.SetData(drive.TotalSize, drive.TotalFreeSpace);
        }
        catch (Exception ex) { Log.Warn("读取 C 盘信息失败：" + ex.Message); }
    }

    public long GetCFreeBytes()
    {
        try { return new DriveInfo("C").TotalFreeSpace; } catch { return -1; }
    }

    private void OnSpaceTick(object sender, EventArgs e)
    {
        if (!Cfg.TrayLowSpaceWarn) return;
        var free = GetCFreeBytes();
        if (free < 0) return;
        var threshold = (long)Cfg.LowSpaceWarnGB * 1024 * 1024 * 1024;
        if (free <= threshold && (DateTime.Now - _lastSpaceWarn).TotalHours >= 6)
        {
            _lastSpaceWarn = DateTime.Now;
            _tray.ShowBalloonTip(4000, "C 盘空间不足",
                $"当前剩余 {Fmt.Size(free)}，低于设定阈值 {Cfg.LowSpaceWarnGB} GB，建议清理垃圾或迁移大文件。",
                ToolTipIcon.Warning);
            RefreshDiskInfo();
        }
    }

    // ---------------- 状态栏 ----------------
    /// <summary>
    /// 申请开始一个重任务（扫描/清理/迁移/删残留）。已有任务在跑时返回 null，
    /// 并在状态栏说明是谁在跑——这样用户不会再遇到「点了没反应」。
    /// </summary>
    public JobHandle BeginJob(string title)
    {
        var job = TaskHub.TryBegin(title, out var busyWith);
        if (job == null)
        {
            SetStatus($"「{busyWith}」正在执行，等它结束或点右下角【取消当前任务】后再操作", true);
            MessageBox.Show(this,
                "已经有任务在跑了：" + busyWith + "\n\n" +
                "同一个时间只允许一个扫描/清理任务，否则两个任务会同时遍历或改动同一批文件：" +
                "磁盘被占满、清理会跳过正在被扫描的文件，严重时还会互相锁文件。\n\n" +
                "等它结束，或点右下角【取消当前任务】后再操作。",
                "请稍候", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return null;
        }
        UpdateJobUi();
        return job;
    }

    public void EndJob(JobHandle job)
    {
        TaskHub.Finish(job);
        UpdateJobUi();
    }

    private void UpdateJobUi()
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(new Action(UpdateJobUi)); return; }
        var job = TaskHub.Current;
        _btnCancelJob.Visible = job != null;
        if (job == null && _statusLabel.Text.StartsWith("●  正在执行"))
        {
            SetDefaultStatus();
        }
    }

    public void SetStatus(string text, bool error = false)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(new Action(() => SetStatus(text, error))); return; }
        _statusLabel.Text = "●  " + text;
        _statusLabel.ForeColor = error ? Theme.Danger : Theme.Text;
        _statusTimer.Stop();
        _statusTimer.Start();
    }

    private void SetDefaultStatus()
    {
        _statusLabel.Text = "●  就绪 · 以管理员权限运行 · 日志：" + Log.FilePath;
        _statusLabel.ForeColor = Theme.SubText;
    }
}
