using System.Windows.Forms;
using PcCleaner.Core;
using PcCleaner.Translate;

namespace PcCleaner.UI;

/// <summary>【划词翻译】页：引擎配置 + 模型下拉/自动刷新 + 热键 + 在线测试。</summary>
public sealed class TranslatePage : UserControl
{
    private readonly MainForm _host;
    private readonly CheckBox _chkEnable = new();
    private readonly ComboBox _engine = new();
    private readonly TextBox _baseUrl = new();
    private readonly ComboBox _model = new();
    private readonly Button _btnModels;
    private readonly Label _modelHint = new();
    private readonly TextBox _hotkey = new();
    private readonly CheckBox _chkMiddle = new();
    private readonly CheckBox _chkClipboard = new();
    private readonly CheckBox _chkOcr = new();
    private readonly NumericUpDown _autoClose = new();
    private readonly NumericUpDown _opacity = new();
    private readonly ComboBox _lang = new();
    private readonly TextBox _testInput = new();
    private readonly Label _testOutput = new();
    private readonly Label _phase = new();
    private bool _testing;
    private bool _refreshing;
    private bool _syncingModel;

    /// <summary>模型文件字节数（读不到算 0，仅用于"哪个更大"的判断）。</summary>
    private static long LenOf(string path)
    {
        try { var fi = new FileInfo(path); return fi.Exists ? fi.Length : 0; } catch { return 0; }
    }

    public TranslatePage(MainForm host)
    {
        _host = host;
        BackColor = Theme.Bg;

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, BackColor = Theme.Bg };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 76f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 28f));

        var head = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };
        var title = Theme.Label("鼠标指向词汇 AI 翻译", false, Theme.Text112);
        title.Location = new Point(0, 0);
        var desc = Theme.Label("把鼠标停在网页/文档的单词上，按热键或点中键即可弹出翻译；取不到时自动改为读取当前选中的文字。支持本地大模型与免费在线接口。", true);
        desc.Location = new Point(0, 28);
        desc.MaximumSize = new Size(1000, 0);
        head.Controls.Add(title);
        head.Controls.Add(desc);
        root.Controls.Add(head, 0, 0);

        // ---------------- 配置区（用表格自动排版，控件之间不会再互相遮挡） ----------------
        var cfg = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 6,
            BackColor = Color.White,
            Padding = new Padding(16, 10, 16, 8)
        };
        for (int i = 0; i < 7; i++) cfg.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        // 第 1 行：启用 / 引擎 / 接口地址
        var row1 = Row();
        _chkEnable.Text = "启用划词翻译";
        _chkEnable.AutoSize = true;
        _chkEnable.Font = Theme.Text10;
        _chkEnable.Margin = new Padding(0, 6, 18, 0);
        row1.Controls.Add(_chkEnable);

        row1.Controls.Add(Caption("翻译引擎"));
        _engine.DropDownStyle = ComboBoxStyle.DropDownList;
        _engine.Width = 176;
        _engine.Margin = new Padding(0, 2, 18, 0);
        _engine.Items.AddRange(new object[] { "内置本地模型（免安装）", "本地 Ollama", "本地 OpenAI 兼容", "在线 MyMemory（备用）", "在线 Google（需能访问）" });
        _engine.SelectedIndexChanged += async (s, e) => await OnEngineChangedAsync();
        row1.Controls.Add(_engine);

        row1.Controls.Add(Caption("接口地址"));
        _baseUrl.Width = 300;
        _baseUrl.Margin = new Padding(0, 2, 18, 0);
        _baseUrl.Leave += async (s, e) => await RefreshModelsAsync(false);
        row1.Controls.Add(_baseUrl);
        cfg.Controls.Add(row1, 0, 0);

        // 第 2 行：模型下拉 + 刷新 + 打开模型目录
        var row2 = Row();
        row2.Controls.Add(Caption("模型名称"));
        _model.DropDownStyle = ComboBoxStyle.DropDown;   // 可下拉选择，也可手动输入
        _model.Width = 300;
        _model.Margin = new Padding(0, 2, 8, 0);
        // 用户自己从下拉里挑过模型，就记一笔：以后刷新列表不再自动换成"更大的那个"
        _model.SelectedIndexChanged += (s, e) =>
        {
            if (_syncingModel || _refreshing || _model.SelectedIndex < 0) return;
            if (_host.Cfg.TranslateEngine != "local-gguf") return;
            if (_host.Cfg.GgufModelManual) return;
            _host.Cfg.GgufModelManual = true;
            _host.Cfg.Save();
            Log.Info($"[翻译] 用户手动选择了内置模型 {_model.Text}，后续不再自动切换");
        };
        row2.Controls.Add(_model);

        _btnModels = Theme.GhostButton("刷新模型列表", 118, 28);
        _btnModels.Margin = new Padding(0, 2, 8, 0);
        _btnModels.Click += async (s, e) => await RefreshModelsAsync(true);
        row2.Controls.Add(_btnModels);

        var btnModelDir = Theme.GhostButton("打开模型目录", 118, 28);
        btnModelDir.Margin = new Padding(0, 2, 0, 0);
        btnModelDir.Click += (s, e) =>
        {
            try
            {
                Directory.CreateDirectory(LocalGgufEngine.ModelsDir);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = LocalGgufEngine.ModelsDir,
                    UseShellExecute = true
                });
            }
            catch (Exception ex) { _host.SetStatus("打不开模型目录：" + ex.Message, true); }
        };
        row2.Controls.Add(btnModelDir);
        cfg.Controls.Add(row2, 0, 1);

        // 第 2.5 行：模型提示（单独一行，长路径也不会压到别的控件）
        var row2b = Row();
        _modelHint.AutoSize = true;
        _modelHint.Font = Theme.Small;
        _modelHint.ForeColor = Theme.SubText;
        _modelHint.Margin = new Padding(0, 0, 0, 0);
        _modelHint.Text = "点【刷新模型列表】读取可用的模型";
        row2b.Controls.Add(_modelHint);
        cfg.Controls.Add(row2b, 0, 2);

        // 第 3 行：热键 / 目标语言 / 两个开关
        var row3 = Row();
        row3.Controls.Add(Caption("热键"));
        _hotkey.Width = 140;
        _hotkey.Margin = new Padding(0, 2, 18, 0);
        row3.Controls.Add(_hotkey);

        row3.Controls.Add(Caption("目标语言"));
        _lang.DropDownStyle = ComboBoxStyle.DropDownList;
        _lang.Width = 100;
        _lang.Margin = new Padding(0, 2, 18, 0);
        _lang.Items.AddRange(new object[] { "zh-CN", "en", "ja", "ko" });
        row3.Controls.Add(_lang);

        _chkMiddle.Text = "中键触发取词";
        _chkMiddle.AutoSize = true;
        _chkMiddle.Margin = new Padding(0, 6, 18, 0);
        row3.Controls.Add(_chkMiddle);

        _chkClipboard.Text = "取不到时读取选中文字";
        _chkClipboard.AutoSize = true;
        _chkClipboard.Margin = new Padding(0, 6, 0, 0);
        row3.Controls.Add(_chkClipboard);

        // 第 5 行：屏幕 OCR（给不开放文字接口的软件兜底）
        var rowOcr = Row();
        _chkOcr.Text = "取不到时用屏幕 OCR 识别（游戏/自绘界面/部分客户端）";
        _chkOcr.AutoSize = true;
        _chkOcr.Margin = new Padding(0, 6, 12, 0);
        rowOcr.Controls.Add(_chkOcr);
        var ocrHint = Theme.Label(ScreenOcr.Available ? "本机 OCR 可用：" + ScreenOcr.EngineName : "本机没有 OCR 语言包（设置 → 时间和语言 → 语言 → 中文/英文 的可选功能里加「光学字符识别」）", true);
        ocrHint.AutoSize = true;
        ocrHint.Margin = new Padding(0, 6, 0, 0);
        ocrHint.ForeColor = ScreenOcr.Available ? Theme.SubText : Color.FromArgb(200, 90, 60);
        rowOcr.Controls.Add(ocrHint);
        cfg.Controls.Add(rowOcr, 0, 4);
        // 第 4 行：自动关闭 / 弹窗不透明度
        var row4 = Row();
        row4.Controls.Add(Caption("结果自动关闭"));
        _autoClose.Width = 64;
        _autoClose.Minimum = 2;
        _autoClose.Maximum = 120;
        _autoClose.Margin = new Padding(0, 2, 6, 0);
        row4.Controls.Add(_autoClose);
        var sec = Theme.Label("秒", true);
        sec.Margin = new Padding(0, 6, 24, 0);
        row4.Controls.Add(sec);

        row4.Controls.Add(Caption("弹窗不透明度"));
        _opacity.Width = 64;
        _opacity.Minimum = 30;
        _opacity.Maximum = 100;
        _opacity.Increment = 5;
        _opacity.Margin = new Padding(0, 2, 6, 0);
        _opacity.ValueChanged += (s, e) => ApplyOpacityPreview();
        row4.Controls.Add(_opacity);
        var pct = Theme.Label("%（100=不透明，越小背景越透，文字也会一起变淡）", true);
        pct.Margin = new Padding(0, 6, 0, 0);
        row4.Controls.Add(pct);
        cfg.Controls.Add(row4, 0, 5);

        // 第 5 行：操作按钮
        var row5 = Row();
        var btnSave = Theme.PrimaryButton("保存并应用", 116, 32);
        btnSave.Margin = new Padding(0, 0, 8, 0);
        btnSave.Click += (s, e) => SaveAndApply();
        row5.Controls.Add(btnSave);

        var btnTestHotkey = Theme.GhostButton("试一下取词", 110, 32);
        btnTestHotkey.Margin = new Padding(0, 0, 8, 0);
        btnTestHotkey.Click += (s, e) => _host.TriggerWordTranslate();
        row5.Controls.Add(btnTestHotkey);

        _phase.AutoSize = true;
        _phase.Font = Theme.Small;
        _phase.ForeColor = Theme.SubText;
        _phase.Margin = new Padding(6, 9, 0, 0);
        row5.Controls.Add(_phase);
        cfg.Controls.Add(row5, 0, 6);

        root.Controls.Add(cfg, 0, 1);

        // ---------------- 测试区 ----------------
        var testWrap = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = Theme.Bg, Padding = new Padding(0, 10, 0, 0) };
        testWrap.RowStyles.Add(new RowStyle(SizeType.Absolute, 26f));
        testWrap.RowStyles.Add(new RowStyle(SizeType.Absolute, 64f));
        testWrap.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        var testTitle = Theme.Label("翻译测试", false, Theme.Bold9);
        testWrap.Controls.Add(testTitle, 0, 0);

        var testBar = new FlowLayoutPanel { Dock = DockStyle.Fill, BackColor = Theme.Bg, WrapContents = false };
        _testInput.Multiline = true;
        _testInput.Height = 54;
        _testInput.Width = 620;
        _testInput.Margin = new Padding(0, 0, 8, 0);
        _testInput.PlaceholderText = "输入单词或句子，例如 resilience";
        testBar.Controls.Add(_testInput);

        var btnTest = Theme.PrimaryButton("翻译", 82, 32);
        btnTest.Margin = new Padding(0, 10, 0, 0);
        btnTest.Click += async (s, e) => await RunTestAsync();
        testBar.Controls.Add(btnTest);
        testWrap.Controls.Add(testBar, 0, 1);

        _testOutput.AutoSize = false;
        _testOutput.Dock = DockStyle.Fill;
        _testOutput.Font = Theme.Text112;
        _testOutput.ForeColor = Theme.Text;
        _testOutput.BackColor = Color.White;
        _testOutput.Padding = new Padding(12);
        _testOutput.Text = "翻译结果会显示在这里";
        testWrap.Controls.Add(_testOutput, 0, 2);
        root.Controls.Add(testWrap, 0, 2);

        var foot = Theme.Label("内置本地模型：模型文件放在 exe 同目录 models\\ 下（.gguf），不用装 Ollama、不用联网；Ollama 地址填 /v1 也可以，会自动纠正。", true);
        root.Controls.Add(foot, 0, 3);

        Controls.Add(root);
        SyncFromConfig();
        Load += async (s, e) => await RefreshModelsAsync(false);
    }

    private static FlowLayoutPanel Row() => new()
    {
        Dock = DockStyle.Fill,
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        WrapContents = false,
        BackColor = Color.White,
        Margin = new Padding(0, 0, 0, 10)
    };

    private static Label Caption(string text)
    {
        var l = Theme.Label(text, false, Theme.Text9);
        l.Margin = new Padding(0, 6, 6, 0);
        return l;
    }

    public void SyncFromConfig()
    {
        var cfg = _host.Cfg;
        _chkEnable.Checked = cfg.TranslateEnabled;
        _engine.SelectedIndex = cfg.TranslateEngine switch
        {
            "local-ollama" => 1,
            "local-openai" => 2,
            "online-mymemory" => 3,
            "online-google" => 4,
            _ => 0
        };
        _baseUrl.Text = ModelCatalog.NormalizeBase(cfg.LocalBaseUrl);
        var currentModel = IsBuiltin ? cfg.GgufModel : cfg.LocalModel;
        if (_model.Items.Count == 0 || !_model.Items.Contains(currentModel)) _model.Text = currentModel;
        _hotkey.Text = cfg.Hotkey;
        _chkMiddle.Checked = cfg.MouseMiddleClick;
        _chkClipboard.Checked = cfg.ClipboardFallback;
        _chkOcr.Checked = cfg.UseScreenOcr;
        _autoClose.Value = Math.Clamp(cfg.AutoCloseSeconds, 2, 120);
        _opacity.Value = Math.Clamp(cfg.TranslatePopupOpacity <= 0 ? 100 : cfg.TranslatePopupOpacity, 30, 100);
        _lang.SelectedItem = cfg.TargetLang;
        if (_lang.SelectedIndex < 0) _lang.SelectedIndex = 0;
        UpdateEngineHint();
    }

    private bool IsOnline => _engine.SelectedIndex >= 3;
    private bool IsMyMemory => _engine.SelectedIndex == 3;
    private bool IsBuiltin => _engine.SelectedIndex == 0;

    private void UpdateEngineHint()
    {
        bool online = IsOnline;
        bool builtin = IsBuiltin;

        _baseUrl.Enabled = !online && !builtin;
        _model.Enabled = !online;
        _btnModels.Enabled = !online;
        _baseUrl.BackColor = (_baseUrl.Enabled) ? Color.White : Color.FromArgb(242, 244, 248);
        _model.BackColor = online ? Color.FromArgb(242, 244, 248) : Color.White;

        if (online)
        {
            _modelHint.ForeColor = Theme.SubText;
            _modelHint.Text = IsMyMemory
                ? "MyMemory 是免费众包记忆库：没有词条时它会原样返回或给出别的语言的译文，程序会把这类结果过滤掉并说明原因；每天约 5000 词免费额度。日常建议用内置本地模型。"
                : "在线引擎不需要模型名，也不依赖本机模型（Google 免费接口在国内网络通常连不上）";
        }
        else if (builtin)
        {
            _modelHint.ForeColor = Theme.SubText;
            _modelHint.Text = "内置模型目录：" + LocalGgufEngine.ModelsDir +
                              "（exe 同目录的 models 文件夹，拷走 exe + models 就能在没装 Ollama 的电脑上用）";
        }
        else
        {
            _modelHint.ForeColor = Theme.SubText;
            _modelHint.Text = "点【刷新模型列表】读取本机已安装的模型，也可以手动输入模型名";
        }
    }

    private async Task OnEngineChangedAsync()
    {
        UpdateEngineHint();
        _model.Items.Clear();
        await RefreshModelsAsync(false);
    }

    /// <summary>刷新模型下拉：内置模型扫 models 目录，Ollama/OpenAI 读本地服务；当前模型不可用时自动切换。</summary>
    private async Task RefreshModelsAsync(bool manual)
    {
        if (_refreshing || IsOnline) return;
        _refreshing = true;
        var oldText = _modelHint.Text;
        _modelHint.ForeColor = Theme.SubText;
        _modelHint.Text = "正在读取模型列表…";
        if (manual) _btnModels.Enabled = false;

        try
        {
            if (IsBuiltin)
            {
                var files = await Task.Run(LocalGgufEngine.ListModels);
                if (files.Count == 0)
                {
                    _modelHint.ForeColor = Theme.Danger;
                    _modelHint.Text = "models 目录里还没有模型文件：请把 .gguf 放到 " + LocalGgufEngine.ModelsDir;
                    return;
                }

                var current = _model.Text.Trim();
                _model.BeginUpdate();
                _model.Items.Clear();
                foreach (var f in files) _model.Items.Add(f);
                _model.EndUpdate();

                var kept = files.FirstOrDefault(f => string.Equals(f, current, StringComparison.OrdinalIgnoreCase));
                var picked = kept;
                // 用户没亲手选过模型时，如果目录里出现了明显更大的模型，自动切过去：
                // 换模型的人不用再去改配置，装好新版模型就直接生效（体积大的一般更聪明）。
                if (!_host.Cfg.GgufModelManual && files.Count > 1)
                {
                    var biggest = files
                        .Select(f => new { Name = f, Len = LenOf(Path.Combine(LocalGgufEngine.ModelsDir, f)) })
                        .OrderByDescending(x => x.Len).First();
                    var curLen = picked != null ? LenOf(Path.Combine(LocalGgufEngine.ModelsDir, picked)) : 0;
                    if (biggest.Len > curLen * 1.5 && biggest.Len > curLen + 100L * 1024 * 1024)
                        picked = biggest.Name;
                }
                if (picked == null)
                {
                    var auto = LocalGgufEngine.ResolvePath(null);
                    picked = auto != null ? Path.GetFileName(auto) : files[0];
                }

                var autoSwitched = !string.Equals(picked, current, StringComparison.OrdinalIgnoreCase) &&
                                   !string.IsNullOrWhiteSpace(current);
                _syncingModel = true;
                try { _model.Text = picked; } finally { _syncingModel = false; }
                _host.Cfg.GgufModel = picked;
                _host.Cfg.Save();

                _modelHint.ForeColor = Theme.SubText;
                _modelHint.Text = autoSwitched
                    ? $"发现更大的模型，已自动从 {current} 换成 {picked}（共 {files.Count} 个内置模型，目录：{LocalGgufEngine.ModelsDir}）"
                    : $"已找到 {files.Count} 个内置模型，当前使用 {picked}（目录：{LocalGgufEngine.ModelsDir}）";

                // 体积提醒：0.5B 级别的模型遇到长句、成语、专业词会明显出错，别让用户以为"翻译功能就这么弱"
                try
                {
                    var full = Path.Combine(LocalGgufEngine.ModelsDir, Path.GetFileName(picked));
                    if (File.Exists(full))
                    {
                        var mb = new FileInfo(full).Length / (1024.0 * 1024.0);
                        if (mb < 700)
                        {
                            _modelHint.ForeColor = Theme.Careful;
                            _modelHint.Text += $"　⚠ 这个模型只有 {mb:F0} MB（0.5B 级），长句、成语和专业词容易翻错；" +
                                                "换成 1.5B 的 GGUF（约 1 GB）质量明显更好，程序会自动选体积最大的那个";
                        }
                    }
                }
                catch { }
                return;
            }

            var engine = _engine.SelectedIndex == 2 ? "local-openai" : "local-ollama";
            var baseUrl = _baseUrl.Text.Trim();
            var result = await ModelCatalog.ListAsync(engine, baseUrl, CancellationToken.None);

            if (!result.Ok)
            {
                _modelHint.ForeColor = Theme.Danger;
                _modelHint.Text = "没读到模型：" + (result.Error ?? "未知原因") + "（也可以手动输入模型名）";
                return;
            }

            var cur = _model.Text.Trim();
            _model.BeginUpdate();
            var items = _model.Items.Cast<object>().Select(o => o.ToString()).ToList();
            foreach (var m in result.Models)
                if (!items.Contains(m)) _model.Items.Add(m);
            _model.EndUpdate();

            var best = ModelCatalog.PickDefault(result.Models, cur, out var switched);
            if (switched)
            {
                _model.Text = best;
                _host.Cfg.LocalModel = best;
                _host.Cfg.Save();
                _modelHint.ForeColor = Theme.Primary;
                var was = string.IsNullOrWhiteSpace(cur) ? "原来没填模型" : $"原来填的 {cur} 在本机没有安装";
                _modelHint.Text = $"已自动选用 {best}（{was}），共 {result.Models.Count} 个可用";
                _host.SetStatus($"翻译模型已自动选用 {best}");
            }
            else
            {
                _modelHint.ForeColor = Theme.SubText;
                _modelHint.Text = $"已读取 {result.Models.Count} 个模型，当前使用 {best}";
            }
        }
        catch (Exception ex)
        {
            _modelHint.ForeColor = Theme.Danger;
            _modelHint.Text = "读取模型列表失败：" + ex.Message;
        }
        finally
        {
            _refreshing = false;
            _btnModels.Enabled = !IsOnline;
            if (_modelHint.Text == "正在读取模型列表…") _modelHint.Text = oldText;
        }
    }

    private void SaveAndApply()
    {
        var cfg = _host.Cfg;
        cfg.TranslateEnabled = _chkEnable.Checked;
        cfg.TranslateEngine = _engine.SelectedIndex switch
        {
            1 => "local-ollama",
            2 => "local-openai",
            3 => "online-mymemory",
            4 => "online-google",
            _ => "local-gguf"
        };
        cfg.LocalBaseUrl = ModelCatalog.NormalizeBase(_baseUrl.Text);
        if (string.IsNullOrWhiteSpace(cfg.LocalBaseUrl)) cfg.LocalBaseUrl = ModelCatalog.DefaultBase(cfg.TranslateEngine);
        _baseUrl.Text = cfg.LocalBaseUrl;

        if (cfg.TranslateEngine == "local-gguf")
        {
            var picked = _model.Text.Trim();
            // 用户在页面上自己改过模型 → 记下来，之后刷新列表不再自动换成"更大的那个"
            if (!string.IsNullOrWhiteSpace(picked) &&
                !string.Equals(picked, cfg.GgufModel, StringComparison.OrdinalIgnoreCase))
                cfg.GgufModelManual = true;
            cfg.GgufModel = picked;
            LocalGgufEngine.Reset();   // 换模型后释放旧模型
        }
        else
        {
            cfg.LocalModel = _model.Text.Trim();
        }
        cfg.Hotkey = _hotkey.Text.Trim();
        cfg.MouseMiddleClick = _chkMiddle.Checked;
        cfg.ClipboardFallback = _chkClipboard.Checked;
        cfg.UseScreenOcr = _chkOcr.Checked;
        cfg.AutoCloseSeconds = (int)_autoClose.Value;
        cfg.TargetLang = _lang.SelectedItem?.ToString() ?? "zh-CN";
        cfg.TranslatePopupOpacity = (int)_opacity.Value;
        cfg.Save();

        _host.ApplyTranslationSettings();
        _phase.ForeColor = Theme.Ok;
        _phase.Text = "已保存并应用";
        _host.SetStatus("划词翻译设置已应用，热键 " + cfg.Hotkey);
    }

    /// <summary>调整透明度时实时预览，不用先保存。</summary>
    private void ApplyOpacityPreview()
    {
        _host.Cfg.TranslatePopupOpacity = (int)_opacity.Value;
        _host.ApplyTranslationSettings();
    }

    private async Task RunTestAsync()
    {
        if (_testing) return;
        var text = _testInput.Text.Trim();
        if (text.Length == 0)
        {
            MessageBox.Show(this, "请输入要翻译的内容。", "提示");
            return;
        }

        _testing = true;
        _testOutput.ForeColor = Theme.Text;
        _testOutput.Text = "翻译中…";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var result = await _host.Translator.TranslateAsync(text, _host.Cfg, CancellationToken.None,
                partial =>
                {
                    if (IsDisposed) return;
                    try
                    {
                        BeginInvoke(new Action(() =>
                        {
                            if (!IsDisposed) _testOutput.Text = partial + "\n\n（正在生成…）";
                        }));
                    }
                    catch { }
                });

            if (result.Ok)
            {
                _testOutput.ForeColor = Theme.Text;
                var tag = result.FromCache ? "缓存命中" : $"{sw.Elapsed.TotalSeconds:0.0} 秒";
                _testOutput.Text = result.Text + "\n\n—— " + result.Provider + " · " + tag;
            }
            else
            {
                _testOutput.ForeColor = Theme.Danger;
                _testOutput.Text = "翻译失败：" + result.Error;
            }
        }
        catch (Exception ex)
        {
            _testOutput.ForeColor = Theme.Danger;
            _testOutput.Text = "翻译异常：" + ex.Message;
        }
        finally
        {
            _testing = false;
        }
    }
}
