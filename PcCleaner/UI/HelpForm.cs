using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;
using PcCleaner.Core;

namespace PcCleaner.UI;

/// <summary>
/// 【帮助】窗口：把随程序内嵌的 README.md 渲染成网页显示（标题、表格、代码块、列表都按格式排好），
/// 左边是目录，点一下跳到对应章节；不联网、不依赖外部 Markdown 库，也不怕用户把 README 删掉。
/// </summary>
public sealed class HelpForm : Form
{
    private const string ResourceName = "PcCleaner.README.md";

    private readonly WebBrowser _web = new();
    private readonly ListBox _toc = new();
    private readonly TextBox _filter = new();
    private readonly RichTextBox _fallback = new();
    private readonly Panel _docHost = new();

    private string _markdown = string.Empty;
    private List<Markdown.TocEntry> _entries = new();
    private bool _docReady;
    private bool _webFailed;

    private HelpForm()
    {
        Text = $"{AppInfo.Name} 帮助　{AppInfo.VersionTag}";
        ClientSize = new Size(1060, 760);
        MinimumSize = new Size(820, 560);
        StartPosition = FormStartPosition.CenterParent;
        Font = Theme.Text9;
        BackColor = Theme.Bg;
        Icon = AppIcon.Get();
        ShowInTaskbar = false;
        DoubleBuffered = true;

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = Theme.Bg };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 76f));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 52f));

        // —— 标题区 ——
        var head = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };
        var title = Theme.Label($"帮助　·　{AppInfo.VersionTag}", false, Theme.Text112);
        title.Location = new Point(18, 12);
        var desc = Theme.Label("下面是程序自带的 README.md（随 exe 内嵌，离线可看）。左侧点章节即可跳转；按 F1 随时打开本窗口。", true);
        desc.Location = new Point(18, 42);
        head.Controls.Add(title);
        head.Controls.Add(desc);
        root.Controls.Add(head, 0, 0);

        // —— 正文：左目录 + 右渲染结果 ——
        var split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Vertical,
            SplitterWidth = 6,
            FixedPanel = FixedPanel.Panel1,
            BackColor = Theme.Border,
            Panel1MinSize = 180
        };

        var left = new Panel { Dock = DockStyle.Fill, BackColor = Color.White, Padding = new Padding(1) };
        _filter.BorderStyle = BorderStyle.FixedSingle;
        _filter.Font = Theme.Text9;
        _filter.ForeColor = Theme.SubText;
        _filter.Text = "搜索章节（输入关键字）";
        _filter.Dock = DockStyle.Top;
        _filter.Height = 26;
        _filter.GotFocus += (s, e) =>
        {
            if (_filter.Text.StartsWith("搜索章节")) { _filter.Text = ""; _filter.ForeColor = Theme.Text; }
        };
        _filter.LostFocus += (s, e) =>
        {
            if (string.IsNullOrWhiteSpace(_filter.Text)) { _filter.Text = "搜索章节（输入关键字）"; _filter.ForeColor = Theme.SubText; }
        };
        _filter.TextChanged += (s, e) => FillToc();

        _toc.Dock = DockStyle.Fill;
        _toc.BorderStyle = BorderStyle.None;
        _toc.Font = Theme.Text9;
        _toc.IntegralHeight = false;
        _toc.HorizontalScrollbar = false;
        _toc.SelectedIndexChanged += (s, e) => JumpToSelected();

        var leftPad = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8, 6, 6, 6), BackColor = Color.White };
        leftPad.Controls.Add(_toc);
        leftPad.Controls.Add(_filter);
        left.Controls.Add(leftPad);
        split.Panel1.Controls.Add(left);

        // 右侧：正常用 WebBrowser 渲染；万一 IE 内核不可用就退回等宽纯文本，至少不白屏
        _docHost.Dock = DockStyle.Fill;
        _docHost.BackColor = Color.White;
        _docHost.Padding = new Padding(1);

        _fallback.Dock = DockStyle.Fill;
        _fallback.BorderStyle = BorderStyle.None;
        _fallback.ReadOnly = true;
        _fallback.WordWrap = true;
        _fallback.Font = new Font("Consolas", 10f);
        _fallback.Visible = false;

        try
        {
            EnsureIe11Emulation();
            _web.Dock = DockStyle.Fill;
            _web.ScriptErrorsSuppressed = true;
            _web.IsWebBrowserContextMenuEnabled = false;
            _web.AllowWebBrowserDrop = false;
            _web.WebBrowserShortcutsEnabled = true;
            _web.DocumentCompleted += (s, e) => { _docReady = true; JumpToSelected(); };
            _web.Navigating += OnWebNavigating;
            _web.NewWindow += (s, e) => e.Cancel = true;
            _docHost.Controls.Add(_web);
        }
        catch (Exception ex)
        {
            Log.Warn("帮助窗创建浏览器控件失败，改用纯文本显示：" + ex.Message);
            _webFailed = true;
            _fallback.Visible = true;
            _docHost.Controls.Add(_fallback);
        }

        split.Panel2.Controls.Add(_docHost);
        var pad = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg, Padding = new Padding(18, 6, 18, 6) };
        pad.Controls.Add(split);
        root.Controls.Add(pad, 0, 1);

        // —— 底部按钮 ——
        var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, BackColor = Theme.Bg, Padding = new Padding(18, 10, 18, 10), WrapContents = false };

        var btnOpen = Theme.GhostButton("用默认程序打开 README.md", 200, 30);
        btnOpen.Click += (s, e) => OpenExternal();
        var btnCopy = Theme.GhostButton("复制全文", 96, 30);
        btnCopy.Click += (s, e) =>
        {
            try { Clipboard.SetText(_markdown); Text = $"{AppInfo.Name} 帮助　{AppInfo.VersionTag}（已复制全文）"; }
            catch { }
        };
        var btnLog = Theme.GhostButton("打开日志目录", 116, 30);
        btnLog.Click += (s, e) => OpenPath(Log.Dir);
        var btnClose = Theme.PrimaryButton("关闭", 96, 30);
        btnClose.Click += (s, e) => Close();

        bar.Controls.Add(btnOpen);
        bar.Controls.Add(btnCopy);
        bar.Controls.Add(btnLog);
        bar.Controls.Add(btnClose);
        root.Controls.Add(bar, 0, 2);

        Controls.Add(root);
        CancelButton = btnClose;
        KeyPreview = true;
        KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) Close(); };

        Shown += (s, e) => { split.SplitterDistance = 240; LoadDoc(); };
    }

    /// <summary>弹出帮助窗口（导航栏、设置页、F1 共用）。</summary>
    public static void ShowHelp(IWin32Window owner)
    {
        using var form = new HelpForm();
        form.ShowDialog(owner);
    }

    private void LoadDoc()
    {
        _markdown = LoadReadme();
        var rendered = Markdown.Render(_markdown);
        _entries = rendered.Toc;

        if (_webFailed)
        {
            _fallback.Text = _markdown;
        }
        else
        {
            _web.DocumentText = BuildHtml(rendered.Html, _markdown);
        }
        FillToc();
    }

    private void FillToc()
    {
        var keyword = _filter.Text.StartsWith("搜索章节") ? "" : _filter.Text.Trim();
        _toc.BeginUpdate();
        _toc.Items.Clear();
        foreach (var e in _entries)
        {
            if (e.Level < 2 || e.Level > 3) continue;         // 目录只收二级/三级标题（一级是文档标题，四级以上太碎）
            if (keyword.Length > 0 && !e.Text.Contains(keyword, StringComparison.OrdinalIgnoreCase)) continue;
            _toc.Items.Add(new TocRow(e));
        }
        _toc.EndUpdate();
    }

    private sealed class TocRow
    {
        public Markdown.TocEntry Entry { get; }
        public TocRow(Markdown.TocEntry e) { Entry = e; }
        public override string ToString() => (Entry.Level >= 3 ? "    " : "") + Entry.Text;
    }

    private void JumpToSelected()
    {
        if (_toc.SelectedItem is not TocRow row) return;
        if (_webFailed) return;
        if (!_docReady) return;
        try
        {
            var el = _web.Document?.GetElementById(row.Entry.Id);
            el?.ScrollIntoView(true);
        }
        catch (Exception ex) { Log.Warn("帮助跳转失败：" + ex.Message); }
    }

    private void OnWebNavigating(object sender, WebBrowserNavigatingEventArgs e)
    {
        var url = e.Url?.ToString() ?? "";
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            // 外链不在这个内嵌浏览器里开（IE 内核打开现代站点基本是白屏），交给系统默认浏览器
            e.Cancel = true;
            ShellUtil.OpenUrl(url);
        }
    }

    private static string BuildHtml(string body, string raw)
    {
        var sb = new StringBuilder(body.Length + 4096);
        sb.AppendLine("<!DOCTYPE html><html><head><meta charset=\"utf-8\">");
        sb.AppendLine("<meta http-equiv=\"X-UA-Compatible\" content=\"IE=edge\">");
        sb.AppendLine("<style>");
        sb.AppendLine(@"
html, body { margin: 0; padding: 0; }
body {
  font-family: 'Microsoft YaHei UI','Microsoft YaHei','Segoe UI',sans-serif;
  font-size: 13.5px; line-height: 1.75; color: #1f2329;
  padding: 18px 26px 40px 26px; background: #ffffff;
}
h1 { font-size: 21px; color: #172033; border-bottom: 2px solid #2f6bff; padding-bottom: 8px; margin: 4px 0 16px; }
h2 { font-size: 17px; color: #172033; border-bottom: 1px solid #dfe5ef; padding-bottom: 6px; margin: 26px 0 12px; }
h3 { font-size: 14.5px; color: #24304a; margin: 20px 0 8px; }
h4 { font-size: 13.5px; color: #24304a; margin: 16px 0 6px; }
p { margin: 8px 0; }
ul, ol { margin: 8px 0 8px 22px; padding: 0; }
li { margin: 3px 0; }
li.sub { list-style-type: circle; margin-left: 14px; }
code { font-family: Consolas,'Courier New',monospace; font-size: 12px; background: #f2f4f8;
       border: 1px solid #e4e8f0; border-radius: 3px; padding: 0 4px; color: #b02a37; }
pre.code { background: #f6f8fb; border: 1px solid #e2e8f2; border-radius: 6px;
       padding: 10px 12px; overflow: auto; margin: 10px 0; }
pre.code code { background: transparent; border: 0; padding: 0; color: #24304a; font-size: 12px; line-height: 1.6; white-space: pre; }
table { border-collapse: collapse; margin: 10px 0 14px; width: 100%; font-size: 12.5px; }
th, td { border: 1px solid #dfe5ef; padding: 6px 9px; text-align: left; vertical-align: top; }
th { background: #f2f5fa; color: #24304a; font-weight: 600; }
tr:nth-child(even) td { background: #fbfcfe; }
blockquote { margin: 10px 0; padding: 6px 12px; border-left: 3px solid #2f6bff;
       background: #f7f9ff; color: #4a5468; }
hr { border: 0; border-top: 1px solid #e4e8f0; margin: 18px 0; }
a { color: #2f6bff; }
");
        sb.AppendLine("</style></head><body>");
        sb.AppendLine(body);
        sb.AppendLine("</body></html>");
        return sb.ToString();
    }

    /// <summary>让内嵌浏览器用 IE11 模式渲染（否则默认可能退到 IE7 模式，表格/圆角会变形）。</summary>
    private static void EnsureIe11Emulation()
    {
        try
        {
            var exe = Path.GetFileName(Environment.ProcessPath ?? "PcCleaner.exe");
            if (string.IsNullOrEmpty(exe)) exe = "PcCleaner.exe";
            using var key = Registry.CurrentUser.CreateSubKey(
                @"Software\Microsoft\Internet Explorer\Main\FeatureControl\FEATURE_BROWSER_EMULATION");
            key?.SetValue(exe, 11001, RegistryValueKind.DWord);
        }
        catch (Exception ex) { Log.Warn("设置 IE 渲染模式失败（不影响使用）：" + ex.Message); }
    }

    private static string LoadReadme()
    {
        try
        {
            using var stream = typeof(HelpForm).Assembly.GetManifestResourceStream(ResourceName);
            if (stream != null)
            {
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }
        }
        catch (Exception ex) { Log.Warn("读取内嵌 README 失败：" + ex.Message); }

        // 内嵌资源意外缺失时退回外部文件，再不行给出明确说明
        var ext = AppInfo.ExternalReadme;
        if (ext != null)
        {
            try { return File.ReadAllText(ext); } catch { }
        }
        return "未找到帮助内容（README.md）。\n\n请到项目目录 D:\\MyApp\\PC助手\\README.md 查看，"
             + "或把 README.md 放到本程序 exe 同目录下再打开本窗口。";
    }

    private void OpenExternal()
    {
        var path = AppInfo.ExternalReadme;
        if (path == null)
        {
            MessageBox.Show(this,
                "本程序目录里没有 README.md。\n\n帮助内容已内嵌在上面的窗口里；"
                + "如果要用编辑器看原文，可把项目的 README.md 复制到：\n" + AppInfo.ExeDir,
                "没有外部 README", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        OpenPath(path);
    }

    private void OpenPath(string path)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "打开失败：" + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
