using System.Drawing;
using System.Windows.Forms;

namespace PcCleaner.UI;

/// <summary>划词翻译的悬浮结果窗：跟随鼠标、深色卡片、自动关闭。</summary>
public sealed class TranslatePopupForm : Form
{
    private readonly Label _sourceLabel = new();
    private readonly Label _translationLabel = new();
    private readonly Label _providerLabel = new();
    private readonly FlowLayoutPanel _flow = new();
    private readonly System.Windows.Forms.Timer _timer = new();
    private int _remaining;

    public int AutoCloseSeconds { get; set; } = 8;

    private int _opacityPercent = 100;

    /// <summary>弹窗不透明度（百分比）。100 完全不透明，数值越小越透（文字也会一起变淡）。</summary>
    public int OpacityPercent
    {
        get => _opacityPercent;
        set
        {
            _opacityPercent = Math.Clamp(value, 30, 100);
            try { Opacity = _opacityPercent / 100.0; } catch { }
        }
    }

    public TranslatePopupForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(26, 34, 50);
        Padding = new Padding(16, 12, 16, 12);
        KeyPreview = true;

        _flow.FlowDirection = FlowDirection.TopDown;
        _flow.WrapContents = false;
        _flow.AutoSize = true;
        _flow.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _flow.BackColor = Color.Transparent;
        _flow.Margin = new Padding(0);
        _flow.Padding = new Padding(0);

        _sourceLabel.AutoSize = true;
        _sourceLabel.MaximumSize = new Size(420, 0);
        _sourceLabel.Font = new Font("Microsoft YaHei UI", 9f);
        _sourceLabel.ForeColor = Color.FromArgb(150, 168, 192);
        _sourceLabel.BackColor = Color.Transparent;
        _sourceLabel.Margin = new Padding(0, 0, 0, 6);

        _translationLabel.AutoSize = true;
        _translationLabel.MaximumSize = new Size(420, 0);
        _translationLabel.Font = new Font("Microsoft YaHei UI", 12.5f, FontStyle.Bold);
        _translationLabel.ForeColor = Color.White;
        _translationLabel.BackColor = Color.Transparent;
        _translationLabel.Margin = new Padding(0, 0, 0, 6);

        _providerLabel.AutoSize = true;
        _providerLabel.Font = new Font("Microsoft YaHei UI", 8f);
        _providerLabel.ForeColor = Color.FromArgb(120, 138, 162);
        _providerLabel.BackColor = Color.Transparent;
        _providerLabel.Margin = new Padding(0);

        _flow.Controls.Add(_sourceLabel);
        _flow.Controls.Add(_translationLabel);
        _flow.Controls.Add(_providerLabel);
        _flow.Location = new Point(Padding.Left, Padding.Top);
        Controls.Add(_flow);

        _timer.Interval = 1000;
        _timer.Tick += (s, e) =>
        {
            _remaining--;
            if (_remaining <= 0)
            {
                _timer.Stop();
                Close();
            }
        };

        Click += (s, e) => CloseTranslation();
        foreach (var c in new Control[] { _sourceLabel, _translationLabel, _providerLabel, _flow })
            c.Click += (s, e) => CloseTranslation();

        KeyDown += (s, e) =>
        {
            if (e.KeyCode == Keys.Escape) CloseTranslation();
        };
    }

    public void ShowResult(string source, string translation, Point cursor, string provider = null)
    {
        _sourceLabel.Text = source;
        _translationLabel.Text = translation;
        _providerLabel.Text = BuildFooter(translation, provider);

        bool isError = translation.StartsWith("翻译中") == false &&
                       (translation.StartsWith("翻译失败") || translation.StartsWith("没有取到"));
        _translationLabel.ForeColor = isError ? Color.FromArgb(255, 150, 140) : Color.White;
        _translationLabel.Font = isError
            ? new Font("Microsoft YaHei UI", 10f)
            : new Font("Microsoft YaHei UI", 12.5f, FontStyle.Bold);

        if (!Visible) Show();
        BringToFront();

        _cursor = cursor;
        ResizeToContent(cursor);

        _remaining = Math.Max(2, AutoCloseSeconds);
        if (translation.StartsWith("翻译中"))
        {
            _timer.Stop();   // 翻译中不自动关闭，等结果回来再计时
        }
        else
        {
            _timer.Stop();
            _timer.Start();
        }

        Activate();
    }

    private Point _cursor;

    /// <summary>流式更新：边生成边显示，位置不动、不启动自动关闭。</summary>
    public void UpdateStreaming(string text)
    {
        if (!Visible || string.IsNullOrEmpty(text)) return;
        _translationLabel.ForeColor = Color.White;
        _translationLabel.Font = new Font("Microsoft YaHei UI", 12.5f, FontStyle.Bold);
        _translationLabel.Text = text;
        _providerLabel.Text = "正在生成…";
        _timer.Stop();
        ResizeToContent(_cursor);
    }

    private void ResizeToContent(Point cursor)
    {
        _flow.PerformLayout();
        var pref = _flow.GetPreferredSize(new Size(452, 0));
        _flow.Size = pref;
        Width = Math.Max(220, pref.Width + Padding.Horizontal);
        Height = Math.Max(70, pref.Height + Padding.Vertical);
        PositionNear(cursor);
    }

    private static string BuildFooter(string translation, string provider)
    {
        var footer = string.IsNullOrEmpty(provider) ? "" : provider;
        if (translation.StartsWith("翻译中")) return (footer.Length > 0 ? footer + " · " : "") + "正在请求…";
        return (footer.Length > 0 ? footer + " · " : "") + "点击或按 Esc 关闭";
    }

    private void CloseTranslation()
    {
        _timer.Stop();
        Hide();
    }

    private void PositionNear(Point cursor)
    {
        var screen = Screen.FromPoint(cursor).WorkingArea;
        int x = cursor.X + 16;
        int y = cursor.Y + 20;

        if (x + Width > screen.Right) x = Math.Max(screen.Left + 4, cursor.X - Width - 12);
        if (y + Height > screen.Bottom) y = Math.Max(screen.Top + 4, cursor.Y - Height - 12);

        Location = new Point(x, y);
    }

    protected override bool ShowWithoutActivation => false;

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            CloseTranslation();
            return;
        }
        base.OnFormClosing(e);
    }
}
