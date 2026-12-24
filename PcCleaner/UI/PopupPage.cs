using System.Windows.Forms;
using PcCleaner.Core;
using PcCleaner.Popup;

namespace PcCleaner.UI;

/// <summary>【弹窗拦截】页：规则管理 + 实时命中记录 + 观察/拦截模式切换。</summary>
public sealed class PopupPage : UserControl
{
    private readonly MainForm _host;
    private readonly CheckBox _chkEnable = new();
    private readonly RadioButton _rdoObserve = new();
    private readonly RadioButton _rdoBlock = new();
    private readonly ComboBox _ruleType = new();
    private readonly TextBox _ruleText = new();
    private readonly ListView _rules = new();
    private readonly ListView _hits = new();
    private readonly Label _phase = new();
    private const int MaxHits = 300;

    public PopupPage(MainForm host)
    {
        _host = host;
        BackColor = Theme.Bg;

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, BackColor = Theme.Bg };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 76f));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 80f));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 28f));

        // 标题
        var head = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };
        var title = Theme.Label("弹窗拦截", false, Theme.Text112);
        title.Location = new Point(0, 0);
        var desc = Theme.Label("监听新出现的顶层窗口，命中规则时关闭它。默认“观察模式”只记录不关闭，确认没有误伤后再切换“拦截模式”。", true);
        desc.Location = new Point(0, 28);
        head.Controls.Add(title);
        head.Controls.Add(desc);
        root.Controls.Add(head, 0, 0);

        // 开关 + 模式 + 添加规则
        var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, BackColor = Theme.Bg, WrapContents = true };
        _chkEnable.Text = "启用弹窗拦截监​听";
        _chkEnable.AutoSize = true;
        _chkEnable.Font = Theme.Text10;
        _chkEnable.Margin = new Padding(0, 8, 18, 0);
        _chkEnable.CheckedChanged += (s, e) => { _host.Cfg.PopupBlockEnabled = _chkEnable.Checked; Save(); };

        _rdoObserve.Text = "观察模式（只记录）";
        _rdoObserve.AutoSize = true;
        _rdoObserve.Margin = new Padding(0, 9, 10, 0);
        _rdoObserve.CheckedChanged += (s, e) => { if (_rdoObserve.Checked) SetMode("observe"); };

        _rdoBlock.Text = "拦截模式（自动关闭）";
        _rdoBlock.AutoSize = true;
        _rdoBlock.Margin = new Padding(0, 9, 18, 0);
        _rdoBlock.CheckedChanged += (s, e) => { if (_rdoBlock.Checked) SetMode("block"); };

        _ruleType.DropDownStyle = ComboBoxStyle.DropDownList;
        _ruleType.Width = 110;
        _ruleType.Items.AddRange(new object[] { "标题关键词", "窗口类名", "进程名" });
        _ruleType.SelectedIndex = 0;
        _ruleType.Margin = new Padding(0, 6, 6, 0);

        _ruleText.Width = 200;
        _ruleText.Margin = new Padding(0, 6, 6, 0);
        _ruleText.PlaceholderText = "例如：广告 / 推广";

        var btnAdd = Theme.PrimaryButton("添加规则", 92, 30);
        btnAdd.Margin = new Padding(0, 4, 8, 0);
        btnAdd.Click += (s, e) => AddRuleFromInput();

        var btnDel = Theme.GhostButton("删除规则", 92, 30);
        btnDel.Margin = new Padding(0, 4, 8, 0);
        btnDel.Click += (s, e) => DeleteSelectedRule();

        var btnLog = Theme.GhostButton("打开日志", 92, 30);
        btnLog.Margin = new Padding(0, 4, 0, 0);
        btnLog.Click += (s, e) => OpenLog();

        bar.Controls.Add(_chkEnable);
        bar.Controls.Add(_rdoObserve);
        bar.Controls.Add(_rdoBlock);
        bar.Controls.Add(_ruleType);
        bar.Controls.Add(_ruleText);
        bar.Controls.Add(btnAdd);
        bar.Controls.Add(btnDel);
        bar.Controls.Add(btnLog);
        root.Controls.Add(bar, 0, 1);

        // 左右两栏
        var split = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Theme.Bg };
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42f));
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58f));

        var leftWrap = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, BackColor = Theme.Bg, Padding = new Padding(0, 0, 8, 0) };
        leftWrap.RowStyles.Add(new RowStyle(SizeType.Absolute, 26f));
        leftWrap.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        var leftTitle = Theme.Label("拦截规则（勾选 = 启用）", false, Theme.Bold9);
        leftWrap.Controls.Add(leftTitle, 0, 0);

        Theme.StyleListView(_rules);
        _rules.CheckBoxes = true;
        _rules.Dock = DockStyle.Fill;
        _rules.Columns.Add("类型", 100);
        _rules.Columns.Add("内容", 220);
        _rules.ItemChecked += (s, e) => OnRuleToggled(e.Item);
        leftWrap.Controls.Add(_rules, 0, 1);
        split.Controls.Add(leftWrap, 0, 0);

        var rightWrap = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = Theme.Bg, Padding = new Padding(8, 0, 0, 0) };
        rightWrap.RowStyles.Add(new RowStyle(SizeType.Absolute, 26f));
        rightWrap.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        rightWrap.RowStyles.Add(new RowStyle(SizeType.Absolute, 34f));

        var rightTitle = Theme.Label("最近出现的窗口（实时）", false, Theme.Bold9);
        rightWrap.Controls.Add(rightTitle, 0, 0);

        Theme.StyleListView(_hits);
        _hits.Dock = DockStyle.Fill;
        _hits.Columns.Add("时间", 66);
        _hits.Columns.Add("处理", 86);
        _hits.Columns.Add("进程", 74);
        _hits.Columns.Add("窗口标题", 190);
        _hits.Columns.Add("命中规则", 120);
        rightWrap.Controls.Add(_hits, 0, 1);

        var hitBar = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        var btnProcRule = Theme.GhostButton("把选中窗口加为进程规则", 180, 28);
        btnProcRule.Click += (s, e) => AddRuleFromHit("process");
        var btnTitleRule = Theme.GhostButton("加为标题规则", 120, 28);
        btnTitleRule.Click += (s, e) => AddRuleFromHit("title");
        var btnClose = Theme.GhostButton("立即关闭该窗口", 130, 28);
        btnClose.Click += (s, e) => CloseSelectedWindow();
        hitBar.Controls.Add(btnProcRule);
        hitBar.Controls.Add(btnTitleRule);
        hitBar.Controls.Add(btnClose);
        rightWrap.Controls.Add(hitBar, 0, 2);

        split.Controls.Add(rightWrap, 1, 0);
        root.Controls.Add(split, 0, 2);

        _phase.AutoSize = true;
        _phase.Font = Theme.Small;
        _phase.ForeColor = Theme.SubText;
        _phase.Text = "提示：拦截模式会发送关闭消息，个别顽固弹窗会被隐藏处理。";
        root.Controls.Add(_phase, 0, 3);

        Controls.Add(root);

        _host.Blocker.Hit += OnHit;
        SyncFromConfig();
    }

    public void SyncFromConfig()
    {
        _chkEnable.Checked = _host.Cfg.PopupBlockEnabled;
        _rdoObserve.Checked = _host.Cfg.PopupMode != "block";
        _rdoBlock.Checked = _host.Cfg.PopupMode == "block";
        ReloadRules();
    }

    private void ReloadRules()
    {
        if (InvokeRequired) { BeginInvoke(new Action(ReloadRules)); return; }
        _rules.BeginUpdate();
        _rules.Items.Clear();
        foreach (var rule in _host.Cfg.PopupRules)
        {
            var li = new ListViewItem(PopupRule.TypeText(rule.Type));
            li.SubItems.Add(rule.Pattern);
            li.Tag = rule;
            li.Checked = rule.Enabled;
            _rules.Items.Add(li);
        }
        _rules.EndUpdate();
    }

    private void OnRuleToggled(ListViewItem item)
    {
        if (item?.Tag is PopupRule rule)
        {
            rule.Enabled = item.Checked;
            Save();
        }
    }

    private void SetMode(string mode)
    {
        _host.Cfg.PopupMode = mode;
        Save();
    }

    private void Save()
    {
        _host.Cfg.Save();
        _host.ApplyPopupSettings();
    }

    private void AddRuleFromInput()
    {
        var text = _ruleText.Text.Trim();
        if (text.Length == 0)
        {
            MessageBox.Show(this, "请先输入规则内容。", "提示");
            return;
        }
        var type = _ruleType.SelectedIndex switch { 1 => "class", 2 => "process", _ => "title" };
        AddRule(type, text);
        _ruleText.Clear();
    }

    private void AddRuleFromHit(string type)
    {
        if (_hits.SelectedItems.Count == 0)
        {
            MessageBox.Show(this, "请先在右侧列表选中一个窗口。", "提示");
            return;
        }
        if (_hits.SelectedItems[0].Tag is not PopupHit hit) return;

        var value = type == "process" ? hit.ProcessName : hit.Title;
        if (string.IsNullOrWhiteSpace(value))
        {
            MessageBox.Show(this, "该窗口没有可用的标题，请改用进程规则。", "提示");
            return;
        }
        AddRule(type, value);
    }

    private void AddRule(string type, string pattern)
    {
        if (_host.Cfg.PopupRules.Any(r => r.Type == type && string.Equals(r.Pattern, pattern, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show(this, "该规则已存在。", "提示");
            return;
        }
        _host.Cfg.PopupRules.Add(new PopupRule { Type = type, Pattern = pattern, Enabled = true });
        Save();
        ReloadRules();
        _phase.Text = $"已添加规则：{PopupRule.TypeText(type)} · {pattern}（当前模式：{(_host.Cfg.PopupMode == "block" ? "拦截" : "观察")}）";
    }

    private void DeleteSelectedRule()
    {
        if (_rules.SelectedItems.Count == 0) return;
        if (_rules.SelectedItems[0].Tag is PopupRule rule)
        {
            _host.Cfg.PopupRules.Remove(rule);
            Save();
            ReloadRules();
        }
    }

    private void CloseSelectedWindow()
    {
        if (_hits.SelectedItems.Count == 0 || _hits.SelectedItems[0].Tag is not PopupHit hit) return;
        try
        {
            Native.PostMessageW(hit.Hwnd, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            _phase.Text = "已发送关闭消息：" + hit.Title;
        }
        catch (Exception ex) { _phase.Text = "关闭失败：" + ex.Message; }
    }

    private void OnHit(PopupHit hit)
    {
        try
        {
            if (IsDisposed) return;
            if (InvokeRequired) { BeginInvoke(new Action<PopupHit>(OnHit), hit); return; }

            var li = new ListViewItem(hit.Time.ToString("HH:mm:ss"));
            li.SubItems.Add(hit.Action);
            li.SubItems.Add(hit.ProcessName);
            li.SubItems.Add(hit.Title);
            li.SubItems.Add(hit.Rule);
            li.Tag = hit;
            if (hit.Action.StartsWith("已发送") || hit.Action.StartsWith("已关闭")) li.ForeColor = Theme.Ok;
            _hits.Items.Insert(0, li);
            while (_hits.Items.Count > MaxHits) _hits.Items.RemoveAt(_hits.Items.Count - 1);
        }
        catch { }
    }

    private void OpenLog()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "\"" + Log.Dir + "\"") { UseShellExecute = true });
        }
        catch { }
    }
}
