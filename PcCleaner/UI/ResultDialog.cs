using System.Windows.Forms;
using PcCleaner.Core;

namespace PcCleaner.UI;

/// <summary>
/// 结果窗：顶部概要 + 中部可纵向滚动的明细列表 + 底部操作。
/// 高度固定上限（不超过屏幕），明细多时用滚动条浏览，避免弹窗撑满屏幕。
/// </summary>
public sealed class ResultDialog : Form
{
    private readonly ListView _list = new();
    private readonly Label _summary = new();
    private readonly string _keyHeader;
    private readonly string _valueHeader;

    private ResultDialog(string title, string summary, IEnumerable<(string key, string value)> rows,
        string keyHeader = "项目", string valueHeader = "明细")
    {
        _keyHeader = keyHeader;
        _valueHeader = valueHeader;

        Text = title;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.Sizable;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        BackColor = Theme.Bg;
        Font = Theme.Text9;
        Padding = new Padding(16);
        ClientSize = new Size(760, 460);
        MinimumSize = new Size(560, 320);

        var work = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 800);
        Height = Math.Min(720, Math.Max(360, work.Height - 120));
        Width = Math.Min(900, Math.Max(640, work.Width - 260));

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = Theme.Bg };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 92f));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 46f));

        var sumPanel = new Panel { Dock = DockStyle.Fill, BackColor = Color.White, Padding = new Padding(14, 10, 14, 10) };
        _summary.Dock = DockStyle.Fill;
        _summary.Font = Theme.Text10;
        _summary.ForeColor = Theme.Text;
        _summary.Text = summary;
        _summary.AutoSize = false;
        sumPanel.Controls.Add(_summary);
        root.Controls.Add(sumPanel, 0, 0);

        Theme.StyleListView(_list);
        _list.Dock = DockStyle.Fill;
        _list.MultiSelect = true;
        _list.Scrollable = true;
        _list.Columns.Add(keyHeader, 210);
        _list.Columns.Add(valueHeader, 520);
        _list.Margin = new Padding(0, 10, 0, 10);
        _list.Resize += (s, e) =>
        {
            if (_list.Columns.Count < 2) return;
            int rest = _list.ClientSize.Width - _list.Columns[0].Width - 4;
            _list.Columns[1].Width = Math.Max(160, rest);
        };
        _list.BeginUpdate();
        foreach (var (k, v) in rows)
        {
            var li = new ListViewItem(k ?? "");
            li.SubItems.Add(v ?? "");
            _list.Items.Add(li);
        }
        _list.EndUpdate();
        if (_list.Items.Count > 0) _list.Items[0].Selected = false;

        var listWrap = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg, Padding = new Padding(0, 10, 0, 8) };
        _list.Dock = DockStyle.Fill;
        listWrap.Controls.Add(_list);
        root.Controls.Add(listWrap, 0, 1);

        var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, BackColor = Theme.Bg };
        var btnClose = Theme.PrimaryButton("关闭", 96, 32);
        btnClose.Click += (s, e) => Close();
        var btnCopy = Theme.GhostButton("复制明细", 96, 32);
        btnCopy.Click += (s, e) =>
        {
            try
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine(summary);
                foreach (ListViewItem li in _list.Items)
                    sb.AppendLine(li.Text + "\t" + (li.SubItems.Count > 1 ? li.SubItems[1].Text : ""));
                Clipboard.SetText(sb.ToString());
                btnCopy.Text = "已复制";
            }
            catch { }
        };
        var btnLog = Theme.GhostButton("打开日志目录", 108, 32);
        btnLog.Click += (s, e) => ShellUtil.OpenFolder(Log.Dir);

        bar.Controls.Add(btnClose);
        bar.Controls.Add(btnCopy);
        bar.Controls.Add(btnLog);
        root.Controls.Add(bar, 0, 2);

        Controls.Add(root);
        CancelButton = btnClose;
        KeyPreview = true;
        KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) Close(); };
        Shown += (s, e) => { if (_list.Columns.Count > 1) _list.Columns[1].Width = Math.Max(200, _list.ClientSize.Width - _list.Columns[0].Width - 4); };
    }

    public static void Show(IWin32Window owner, string title, string summary,
        IEnumerable<(string key, string value)> rows, string keyHeader = "项目", string valueHeader = "明细")
    {
        using var dlg = new ResultDialog(title, summary, rows, keyHeader, valueHeader);
        dlg.ShowDialog(owner);
    }
}
