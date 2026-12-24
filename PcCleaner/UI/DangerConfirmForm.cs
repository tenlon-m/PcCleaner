using System.Windows.Forms;
using PcCleaner.Core;

namespace PcCleaner.UI;

/// <summary>
/// 危险操作的二次确认窗：把「会影响什么」逐条列出来，并且必须勾选「我已了解」才能点继续。
/// 用于改网络协议栈、改代理、批量删文件这类不可撤销或需要重启的系统级动作。
/// </summary>
public sealed class DangerConfirmForm : Form
{
    private readonly CheckBox _ack;
    private readonly Button _ok;

    private DangerConfirmForm(string title, string headline, string[] impacts, string confirmText)
    {
        Text = title;
        ClientSize = new Size(560, 0);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        Font = Theme.Text9;
        BackColor = Color.White;
        Padding = new Padding(20);

        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink
        };

        var head = new Label
        {
            Text = headline,
            AutoSize = true,
            MaximumSize = new Size(500, 0),
            Font = Theme.Text112,
            ForeColor = Theme.Danger,
            Margin = new Padding(0, 0, 0, 12)
        };
        body.Controls.Add(head);

        var list = new Label
        {
            Text = string.Join("\n", impacts.Select(i => "· " + i)),
            AutoSize = true,
            MaximumSize = new Size(500, 0),
            Font = Theme.Text9,
            ForeColor = Theme.Text,
            Margin = new Padding(0, 0, 0, 14)
        };
        body.Controls.Add(list);

        _ack = new CheckBox
        {
            Text = confirmText,
            AutoSize = true,
            Font = Theme.Text9,
            Margin = new Padding(0, 0, 0, 14)
        };
        _ack.CheckedChanged += (s, e) => _ok.Enabled = _ack.Checked;
        body.Controls.Add(_ack);

        var bar = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            Dock = DockStyle.Fill,
            Margin = new Padding(0)
        };
        var cancel = new Button { Text = "取消", Width = 88, Height = 30, DialogResult = DialogResult.Cancel };
        _ok = new Button { Text = "继续", Width = 96, Height = 30, Enabled = false, DialogResult = DialogResult.OK };
        _ok.Font = Theme.Bold9;
        bar.Controls.Add(cancel);
        bar.Controls.Add(_ok);
        body.Controls.Add(bar);

        Controls.Add(body);
        AcceptButton = null;
        CancelButton = cancel;
        ActiveControl = _ack;
        ClientSize = new Size(560, body.PreferredSize.Height + 40);
    }

    /// <summary>弹出危险确认；返回 true 表示用户勾选并点了继续。</summary>
    public static bool Ask(IWin32Window owner, string title, string headline, string[] impacts,
        string confirmText = "我已了解上述影响，仍要继续")
    {
        using var form = new DangerConfirmForm(title, headline, impacts, confirmText);
        var ok = form.ShowDialog(owner) == DialogResult.OK;
        Log.Info(ok
            ? $"[确认] 危险操作已确认：{title}"
            : $"[确认] 危险操作已取消：{title}");
        return ok;
    }
}
