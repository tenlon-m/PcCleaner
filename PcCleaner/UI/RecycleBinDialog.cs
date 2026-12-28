using System.Windows.Forms;
using PcCleaner.Clean;
using PcCleaner.Core;

namespace PcCleaner.UI;

/// <summary>
/// 「回收站明细与清空」窗：先扫描出每个磁盘回收站里到底有什么（文件夹/文件、各项大小、原路径、删除时间），
/// 再带进度条逐个磁盘清空，过程中和结束后都把结果写回同一张表，不再只有一个"已清空"的黑洞提示。
/// </summary>
public sealed class RecycleBinDialog : Form
{
    private readonly ListView _driveList = new();
    private readonly ListView _entryList = new();
    private readonly ProgressBar _bar = new();
    private readonly Label _stage = new();
    private readonly Label _sum = new();
    private readonly Button _btnEmpty;
    private readonly Button _btnRescan;
    private readonly Button _btnClose;

    private List<RecycleDriveInfo> _drives = new();
    private CancellationTokenSource _scanCts;
    private bool _busy;         // 扫描或清空中，禁止关闭窗口
    private bool _clearing;
    private bool _measuring;    // 后台实测文件夹占用中

    /// <summary>这次打开是否真的执行过清空（主界面据此刷新磁盘条与状态栏）。</summary>
    public bool Emptied { get; private set; }

    public RecycleBinDialog()
    {
        Text = "回收站明细与清空";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.Sizable;
        MinimizeBox = false;
        ShowInTaskbar = false;
        BackColor = Theme.Bg;
        Font = Theme.Text9;
        Padding = new Padding(16);

        var work = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 800);
        Width = Math.Min(1000, Math.Max(760, work.Width - 320));
        Height = Math.Min(700, Math.Max(520, work.Height - 160));
        MinimumSize = new Size(700, 460);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, BackColor = Theme.Bg };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 58f));   // 标题
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 46f));   // 进度条 + 状态
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 150f));  // 磁盘汇总
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));   // 明细
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 46f));   // 按钮

        var headPanel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, BackColor = Theme.Bg };
        headPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 38f));
        headPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 20f));
        var head = new Label
        {
            Text = "把每个磁盘回收站里的东西先摊开看清楚，再决定清不清。上面是各盘汇总（文件夹/文件个数、占用大小），点一行看下面的具体条目。",
            Dock = DockStyle.Fill,
            Font = Theme.Text9,
            ForeColor = Theme.SubText,
            AutoSize = false
        };
        headPanel.Controls.Add(head, 0, 0);
        _sum = Theme.Label("", true);
        _sum.Dock = DockStyle.Fill;
        _sum.AutoSize = false;
        _sum.ForeColor = Theme.Text;
        _sum.Text = "正在准备…";
        headPanel.Controls.Add(_sum, 0, 1);
        root.Controls.Add(headPanel, 0, 0);

        var progPanel = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };
        _bar.Dock = DockStyle.Top;
        _bar.Height = 16;
        _bar.Minimum = 0;
        _bar.Maximum = 100;
        _bar.Style = ProgressBarStyle.Continuous;
        _stage.Dock = DockStyle.Fill;
        _stage.Font = Theme.Small;
        _stage.ForeColor = Theme.SubText;
        _stage.Text = "准备扫描…";
        progPanel.Controls.Add(_stage);
        progPanel.Controls.Add(_bar);
        root.Controls.Add(progPanel, 0, 1);

        var driveWrap = new Panel { Dock = DockStyle.Fill, BackColor = Color.White, Padding = new Padding(1) };
        Theme.StyleListView(_driveList);
        _driveList.Dock = DockStyle.Fill;
        _driveList.Columns.Add("磁盘", 90);
        _driveList.Columns.Add("文件夹", 80, HorizontalAlignment.Right);
        _driveList.Columns.Add("文件", 80, HorizontalAlignment.Right);
        _driveList.Columns.Add("合计项数", 90, HorizontalAlignment.Right);
        _driveList.Columns.Add("占用大小", 110, HorizontalAlignment.Right);
        _driveList.Columns.Add("状态 / 说明", 420);
        _driveList.SelectedIndexChanged += (s, e) => ShowEntries();
        driveWrap.Controls.Add(_driveList);
        root.Controls.Add(driveWrap, 0, 2);

        var entryWrap = new Panel { Dock = DockStyle.Fill, BackColor = Color.White, Padding = new Padding(1), Margin = new Padding(0, 10, 0, 10) };
        Theme.StyleListView(_entryList);
        _entryList.Dock = DockStyle.Fill;
        _entryList.Columns.Add("名称", 220);
        _entryList.Columns.Add("类型", 70);
        _entryList.Columns.Add("大小", 90, HorizontalAlignment.Right);
        _entryList.Columns.Add("原位置（删除前）", 400);
        _entryList.Columns.Add("删除时间", 130);
        // 原位置列跟随窗口变宽，避免长路径被截断（鼠标停上去也能看全文）
        var tip = new ToolTip { AutoPopDelay = 20000, InitialDelay = 400, ReshowDelay = 100 };
        _entryList.Resize += (s, e) =>
        {
            if (_entryList.Columns.Count < 5) return;
            int fixedW = _entryList.Columns[0].Width + _entryList.Columns[1].Width
                         + _entryList.Columns[2].Width + _entryList.Columns[4].Width + 8;
            _entryList.Columns[3].Width = Math.Max(200, _entryList.ClientSize.Width - fixedW);
        };
        _entryList.MouseMove += (s, e) =>
        {
            var hit = _entryList.HitTest(e.Location);
            if (hit.Item == null || hit.SubItem == null) { tip.SetToolTip(_entryList, ""); return; }
            var text = hit.SubItem.Text;
            tip.SetToolTip(_entryList, text.Length > 40 ? text : "");
        };
        entryWrap.Controls.Add(_entryList);
        root.Controls.Add(entryWrap, 0, 3);

        var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, BackColor = Theme.Bg, Margin = new Padding(0) };
        _btnClose = Theme.PrimaryButton("关闭", 96, 32);
        _btnClose.Click += (s, e) => { if (!_busy) Close(); };
        _btnRescan = Theme.GhostButton("重新扫描", 100, 32);
        _btnRescan.Click += (s, e) => StartScan();
        var btnOpen = Theme.GhostButton("打开回收站", 108, 32);
        btnOpen.Click += (s, e) => ShellUtil.OpenRecycleBin();
        var btnCopy = Theme.GhostButton("复制明细", 96, 32);
        btnCopy.Click += (s, e) => CopyDetails();
        _btnEmpty = Theme.DangerButton("清空所选磁盘（不可恢复）", 190, 32);
        _btnEmpty.Enabled = false;
        _btnEmpty.Click += async (s, e) => await DoEmpty();

        bar.Controls.Add(_btnClose);
        bar.Controls.Add(_btnRescan);
        bar.Controls.Add(btnCopy);
        bar.Controls.Add(btnOpen);
        bar.Controls.Add(_btnEmpty);
        root.Controls.Add(bar, 0, 4);

        Controls.Add(root);
        CancelButton = _btnClose;
        KeyPreview = true;
        KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape && !_busy) Close(); };
        FormClosing += (s, e) =>
        {
            if (_busy && !_clearing) { _scanCts?.Cancel(); return; }
            if (_busy) { e.Cancel = true; }        // 清空中不许关，避免留下半个状态
        };
        Shown += (s, e) => StartScan();
    }

    // ------------------------------------------------------------------ 扫描

    private async void StartScan()
    {
        if (_busy) return;
        _busy = true;
        _btnEmpty.Enabled = false;
        _btnRescan.Enabled = false;
        _driveList.Items.Clear();
        _entryList.Items.Clear();
        _bar.Value = 0;
        _stage.Text = "正在扫描回收站…";
        _sum.Text = "";
        _scanCts?.Cancel();
        _scanCts = new CancellationTokenSource();
        var ct = _scanCts.Token;

        var progress = new Progress<RecycleProgress>(p =>
        {
            _bar.Value = Math.Clamp(p.Percent, 0, 100);
            _stage.Text = p.Message;
        });

        try
        {
            var drives = await Task.Run(() => RecycleBinInspector.Scan(progress, ct), ct);
            _drives = drives;
            FillDriveList();
            _sum.Text = Summarize(drives);
            _stage.Text = drives.Any(d => d.ItemCount > 0 || d.QueryCount > 0)
                ? "扫描完成：点上面的磁盘看明细，核对无误后再点右下角清空。"
                : "所有本地磁盘的回收站都是空的。";
        }
        catch (OperationCanceledException)
        {
            _stage.Text = "扫描已取消";
        }
        catch (Exception ex)
        {
            _stage.Text = "扫描失败：" + ex.Message;
            Log.Error("[回收站] 扫描失败", ex);
        }
        finally
        {
            _busy = false;
            _btnRescan.Enabled = true;
            _btnEmpty.Enabled = _drives.Any(d => d.ItemCount > 0 || d.QueryCount > 0);
            if (_driveList.Items.Count > 0) _driveList.Items[0].Selected = true;
        }

        RunFolderMeasure();
    }

    /// <summary>首屏先出"项数 + 准确总大小"，文件夹的实测占用随后补（$I 里通常不写文件夹大小）。</summary>
    private async void RunFolderMeasure()
    {
        if (_measuring) return;
        _measuring = true;
        try
        {
            foreach (var d in _drives.Where(x => x.Folders > 0).ToList())
            {
                var dd = d;
                var p = new Progress<(int done, int total)>(t =>
                    _stage.Text = $"正在实测 {dd.DriveName} 里文件夹的实际占用：{t.done}/{t.total} 个…");
                await Task.Run(() => RecycleBinInspector.MeasureFolders(dd, (i, n) => ((IProgress<(int, int)>)p).Report((i, n)), CancellationToken.None));
                dd.Bytes = dd.Entries.Where(x => !x.IsFolder).Sum(x => x.Bytes) + dd.FolderBytes;
                RefreshDriveRow(dd);
                ShowEntries();
            }
        }
        catch (Exception ex)
        {
            Log.Warn("[回收站] 统计文件夹大小失败：" + ex.Message);
        }
        finally
        {
            _measuring = false;
            _sum.Text = Summarize(_drives);
            _stage.Text = "文件夹实际占用已统计完。点上面的磁盘看明细，确认后再点右下角清空。";
            _bar.Value = 0;
        }
    }

    private void RefreshDriveRow(RecycleDriveInfo d)
    {
        foreach (ListViewItem li in _driveList.Items)
        {
            if (!ReferenceEquals(li.Tag, d)) continue;
            li.SubItems[1].Text = d.Folders.ToString("N0");
            li.SubItems[2].Text = d.Files.ToString("N0");
            li.SubItems[3].Text = d.ItemCount.ToString("N0");
            li.SubItems[4].Text = d.SizeText;
            if (d.Status.Length == 0 && d.Folders > 0)
                li.SubItems[5].Text = $"{d.Entries.Count} 条明细可查看（文件夹占用已实测 {Fmt.Size(d.FolderBytes)}）";
            break;
        }
    }

    private static string Summarize(List<RecycleDriveInfo> ds)
    {
        int f = ds.Sum(d => d.Folders), n = ds.Sum(d => d.Files);
        long b = ds.Sum(d => d.Bytes > 0 ? d.Bytes : d.QuerySize);
        var withItems = ds.Where(d => d.ItemCount > 0 || d.QueryCount > 0).Select(d => d.DriveName).ToList();
        if (withItems.Count == 0) return "所有本地磁盘的回收站都是空的。";
        return $"合计：文件夹 {f} 个、文件 {n} 个，约 {Fmt.Size(b)}（{string.Join("、", withItems)}）";
    }

    private void FillDriveList()
    {
        _driveList.BeginUpdate();
        _driveList.Items.Clear();
        foreach (var d in _drives)
        {
            var li = new ListViewItem(d.DriveName);
            li.SubItems.Add(d.Folders.ToString("N0"));
            li.SubItems.Add(d.Files.ToString("N0"));
            li.SubItems.Add(d.ItemCount.ToString("N0"));
            li.SubItems.Add(d.SizeText);
            var note = d.Problems.Count > 0 ? string.Join("；", d.Problems)
                : (d.ItemCount == 0 ? "空" : $"{d.Entries.Count} 条明细可查看");
            li.SubItems.Add(note);
            li.Tag = d;
            if (d.ItemCount == 0 && d.QueryCount == 0) li.ForeColor = Theme.SubText;
            _driveList.Items.Add(li);
        }
        _driveList.EndUpdate();
    }

    private void ShowEntries()
    {
        if (_driveList.SelectedItems.Count == 0) return;
        if (_driveList.SelectedItems[0].Tag is not RecycleDriveInfo d) return;

        _entryList.BeginUpdate();
        _entryList.Items.Clear();
        const int cap = 3000;                 // 上万条也不卡界面，超出部分靠日志和"复制明细"
        int shown = 0;
        foreach (var e in d.Entries.OrderByDescending(x => x.Bytes))
        {
            if (shown++ >= cap) break;
            var li = new ListViewItem(e.Name);
            li.SubItems.Add(e.IsFolder ? "文件夹" : "文件");
            li.SubItems.Add(e.Bytes > 0 ? Fmt.Size(e.Bytes) : "—");
            li.SubItems.Add(string.IsNullOrEmpty(e.OriginalPath) ? "（元数据里没记）" : e.OriginalPath);
            li.SubItems.Add(e.DeletedAt.HasValue ? e.DeletedAt.Value.ToString("yyyy-MM-dd HH:mm") : "—");
            _entryList.Items.Add(li);
        }
        _entryList.EndUpdate();

        if (d.Entries.Count > cap)
            _stage.Text = $"{d.DriveName} 共 {d.Entries.Count} 项，表格只列前 {cap} 项（按大小排序），完整清单见日志。";
    }

    // ------------------------------------------------------------------ 清空

    private async Task DoEmpty()
    {
        if (_busy) return;
        var targets = _drives.Where(d => d.ItemCount > 0 || d.QueryCount > 0).ToList();
        if (targets.Count == 0)
        {
            MessageBox.Show(this, "所有本地磁盘的回收站都是空的。", "清空回收站");
            return;
        }

        int f = targets.Sum(d => d.Folders), n = targets.Sum(d => d.Files);
        long b = targets.Sum(d => d.Bytes > 0 ? d.Bytes : d.QuerySize);
        var lines = new List<string>
        {
            $"包含 {targets.Count} 个磁盘的回收站：文件夹 {f} 个、文件 {n} 个，合计约 {Fmt.Size(b)}",
            "清空后无法恢复（不会进回收站）；想留的东西请先在资源管理器里还原。",
            "正在被程序占用的条目可能清不掉，会如实列出剩余项数。"
        };
        foreach (var d in targets)
            lines.Add($"{d.DriveName}　文件夹 {d.Folders} 个、文件 {d.Files} 个、{d.SizeText}"
                      + (d.QueryCount > d.ItemCount ? $"（系统口径 {d.QueryCount} 项）" : ""));

        if (!DangerConfirmForm.Ask(this, "清空回收站", "以下回收站内容将被永久删除：", lines.ToArray(),
                "我已了解清空后无法恢复，仍要清空"))
            return;

        _busy = true;
        _clearing = true;
        Emptied = true;
        _btnEmpty.Enabled = false;
        _btnRescan.Enabled = false;
        _btnClose.Enabled = false;
        _bar.Value = 0;

        IProgress<RecycleProgress> progress = new Progress<RecycleProgress>(p =>
        {
            _bar.Value = Math.Clamp(p.Percent, 0, 100);
            _stage.Text = p.Message;
        });

        try
        {
            for (int i = 0; i < targets.Count; i++)
            {
                var d = targets[i];
                progress.Report(new RecycleProgress
                {
                    Stage = "清空",
                    Percent = (int)((double)i / targets.Count * 100),
                    Message = $"正在清空 {d.DriveName} 回收站（第 {i + 1}/{targets.Count} 个磁盘，{d.ItemCount} 项 / {d.SizeText}）…"
                });

                var cur = d;
                await Task.Run(() => RecycleBinInspector.EmptyOne(cur));

                // 更新那一行的状态
                foreach (ListViewItem li in _driveList.Items)
                {
                    if (li.Tag == d)
                    {
                        li.SubItems[5].Text = d.Status;
                        li.ForeColor = d.Status.StartsWith("已清空") ? Theme.Ok
                            : d.Status.StartsWith("部分") ? Theme.Careful : Theme.Danger;
                        li.Selected = false;
                        break;
                    }
                }
                progress.Report(new RecycleProgress
                {
                    Stage = "清空",
                    Percent = (int)((double)(i + 1) / targets.Count * 100),
                    Message = $"{d.DriveName}：{d.Status}"
                });
            }

            _bar.Value = 100;
            int okCount = targets.Count(d => d.Status.StartsWith("已清空"));
            int partial = targets.Count(d => d.Status.StartsWith("部分"));
            long released = targets.Where(d => d.Status.StartsWith("已清空")).Sum(d => d.Bytes > 0 ? d.Bytes : d.QuerySize);
            var tail = $"完成：{okCount} 个磁盘已清空" + (partial > 0 ? $"，{partial} 个部分残留" : "")
                       + (okCount > 0 ? $"，共释放 {Fmt.Size(released)}" : "") + "。";
            _stage.Text = tail + (targets.Any(d => !d.Status.StartsWith("已清空")) ? " 剩余条目被程序占用时，关掉相关程序再点一次。" : "");
            _sum.Text = tail;

            if (!Visible) { /* 窗口在，不需要气泡 */ }
        }
        catch (Exception ex)
        {
            _stage.Text = "清空时出错：" + ex.Message;
            Log.Error("[回收站] 清空失败", ex);
        }
        finally
        {
            _busy = false;
            _clearing = false;
            _btnRescan.Enabled = true;
            _btnClose.Enabled = true;
            _btnEmpty.Enabled = true;
        }
    }

    private void CopyDetails()
    {
        try
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine(_sum.Text.Length > 0 ? _sum.Text : _stage.Text);
            foreach (var d in _drives)
            {
                sb.AppendLine();
                sb.AppendLine($"【{d.DriveName}】文件夹 {d.Folders} 个、文件 {d.Files} 个、合计 {d.ItemCount} 项、{d.SizeText}"
                              + (d.Status.Length > 0 ? "；" + d.Status : "")
                              + (d.Problems.Count > 0 ? "；" + string.Join("；", d.Problems) : ""));
                foreach (var e in d.Entries)
                    sb.AppendLine($"  {(e.IsFolder ? "[文件夹]" : "[文件]")} {e.Name}\t{(e.Bytes > 0 ? Fmt.Size(e.Bytes) : "—")}\t"
                                  + (e.OriginalPath.Length > 0 ? e.OriginalPath : "（无原路径）") + "\t"
                                  + (e.DeletedAt.HasValue ? e.DeletedAt.Value.ToString("yyyy-MM-dd HH:mm") : "—"));
            }
            Clipboard.SetText(sb.ToString());
            _stage.Text = "明细已复制到剪贴板。";
        }
        catch (Exception ex) { _stage.Text = "复制失败：" + ex.Message; }
    }
}
