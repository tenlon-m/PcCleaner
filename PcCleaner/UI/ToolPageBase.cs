using System.Drawing;
using System.Windows.Forms;
using PcCleaner.Core;

namespace PcCleaner.UI;

/// <summary>工具页统一骨架：标题区 + 工具条 + 主体 + 底部状态/说明。</summary>
public abstract class ToolPageBase : UserControl
{
    protected MainForm Host { get; }
    protected Panel Body { get; } = new();
    protected FlowLayoutPanel Toolbar { get; } = new();
    protected Label Status { get; } = new();
    protected Label FootNote { get; } = new();

    private readonly TableLayoutPanel _root;
    private readonly Panel _head;
    private readonly Label _lblDesc;
    private readonly Panel _footPanel;
    private int _headH = 72, _footH = 46;

    /// <summary>按宽度折行后的文本高度（GDI 度量，和 Label 实际绘制一致）。</summary>
    private static int MeasureWrap(string text, Font font, int width)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        if (width < 20) width = 20;
        var size = TextRenderer.MeasureText(text, font, new Size(width, int.MaxValue),
            TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPadding);
        return Math.Max(font.Height, size.Height);
    }

    protected ToolPageBase(MainForm host, string title, string desc, string foot)
    {
        Host = host;
        BackColor = Theme.Bg;

        _root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, BackColor = Theme.Bg };
        _root.RowStyles.Add(new RowStyle(SizeType.Absolute, _headH));
        _root.RowStyles.Add(new RowStyle(SizeType.Absolute, 44f));
        _root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        _root.RowStyles.Add(new RowStyle(SizeType.Absolute, _footH));

        // —— 标题区：说明文字按宽度折行，行高随行数伸缩 ——
        _head = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };
        var lblTitle = Theme.Label(title, false, Theme.Text112);
        lblTitle.Location = new Point(0, 0);
        _lblDesc = Theme.Label(desc, true);
        _lblDesc.AutoSize = false;
        _lblDesc.Location = new Point(0, 30);
        _head.Controls.Add(lblTitle);
        _head.Controls.Add(_lblDesc);
        _root.Controls.Add(_head, 0, 0);

        Toolbar.Dock = DockStyle.Fill;
        Toolbar.BackColor = Theme.Bg;
        Toolbar.WrapContents = false;
        Toolbar.Padding = new Padding(0, 4, 0, 0);
        _root.Controls.Add(Toolbar, 0, 1);

        Body.Dock = DockStyle.Fill;
        Body.BackColor = Theme.Bg;
        _root.Controls.Add(Body, 0, 2);

        // —— 底部：状态行 + 说明（说明折行显示，不再被裁掉）——
        Status.AutoSize = true;
        Status.Font = Theme.Small;
        Status.ForeColor = Theme.SubText;
        Status.Location = new Point(0, 3);
        FootNote.AutoSize = false;
        FootNote.Font = Theme.Small;
        FootNote.ForeColor = Theme.SubText;
        FootNote.Location = new Point(0, 22);
        FootNote.Text = foot;

        _footPanel = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };
        _footPanel.Controls.Add(Status);
        _footPanel.Controls.Add(FootNote);
        _root.Controls.Add(_footPanel, 0, 3);

        _head.SizeChanged += (s, e) => FitHead();
        _footPanel.SizeChanged += (s, e) => FitFoot();
        Status.TextChanged += (s, e) => FitFoot();
        FootNote.TextChanged += (s, e) => FitFoot();
        Controls.Add(_root);
        FitHead();
        FitFoot();
    }

    private void FitHead()
    {
        int w = UsableWidth(_head.ClientSize.Width);
        int h = MeasureWrap(_lblDesc.Text, _lblDesc.Font, w);
        if (_lblDesc.Width != w || _lblDesc.Height != h) _lblDesc.SetBounds(0, 30, w, h);
        int need = 30 + h + 6;
        if (need != _headH)
        {
            _headH = need;
            _root.RowStyles[0] = new RowStyle(SizeType.Absolute, need);
        }
    }

    /// <summary>控件还没被布局时宽度会是默认值（150/200），这时先按 900 估，等真正布局后再修正。</summary>
    private static int UsableWidth(int w) => w >= 300 ? w : 900;

    private void FitFoot()
    {
        int w = UsableWidth(_footPanel.ClientSize.Width);
        int statusH = string.IsNullOrEmpty(Status.Text) ? 0 : MeasureWrap(Status.Text, Status.Font, w);
        int top = 3 + statusH + (statusH > 0 ? 3 : 0);
        int h = MeasureWrap(FootNote.Text, FootNote.Font, w);
        if (FootNote.Top != top || FootNote.Width != w || FootNote.Height != h)
            FootNote.SetBounds(0, top, w, h);
        int need = top + h + 6;
        if (need != _footH)
        {
            _footH = need;
            _root.RowStyles[3] = new RowStyle(SizeType.Absolute, need);
        }
    }

    // 页面第一次显示、被拉伸、父容器重排时都重新量一次：
    // 启动时直接进某一页，WinForms 的布局顺序和手点导航不完全一样，只靠 SizeChanged 有可能错过一次。
    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible) { FitHead(); FitFoot(); }
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        FitHead();
        FitFoot();
    }

    protected void Say(string text, bool error = false)
    {
        Status.Text = text;
        Status.ForeColor = error ? Theme.Danger : Theme.SubText;
        Host.SetStatus(text, error);
    }

    protected Button AddButton(string text, EventHandler onClick, bool primary = false, int width = 116, bool danger = false)
    {
        var b = primary ? Theme.PrimaryButton(text, width, 30)
            : danger ? Theme.DangerButton(text, width, 30)
            : Theme.GhostButton(text, width, 30);
        b.Margin = new Padding(0, 0, 8, 0);
        if (onClick != null) b.Click += onClick;
        Toolbar.Controls.Add(b);
        return b;
    }

    protected void AddToolbarLabel(string text)
    {
        var l = Theme.Label(text, false, Theme.Text9);
        l.Margin = new Padding(6, 8, 4, 0);
        Toolbar.Controls.Add(l);
    }
}

