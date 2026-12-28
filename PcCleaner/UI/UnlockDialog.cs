using System.Diagnostics;
using PcCleaner.Core;

namespace PcCleaner.UI;

/// <summary>
/// 「解除占用」窗口：从资源管理器右键进来，列出谁占着这个文件/文件夹，
/// 允许结束可结束的进程；系统关键进程一律禁止并写明原因。
/// </summary>
public sealed class UnlockDialog : Form
{
    private readonly string _path;
    private readonly Label _head = new();
    private readonly Label _state = new();
    private readonly Label _hint = new();
    private readonly ListView _list = new();
    private readonly Button _btnRescan;
    private readonly Button _btnKill;
    private readonly Button _btnCopy;
    private readonly Button _btnOpen;
    private readonly bool _fromShell;
    private LockerScan _scan;

    public UnlockDialog(string path, bool fromShell = true)
    {
        _path = path ?? "";
        _fromShell = fromShell;

        Text = "解除文件/文件夹占用";
        BackColor = Theme.Bg;
        Font = Theme.Text9;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(860, 520);
        MinimumSize = new Size(720, 420);
        ShowInTaskbar = true;
        KeyPreview = true;

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, BackColor = Theme.Bg };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 132f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(root);

        // ---- 目标 + 状态 ----
        var top = new Panel { Dock = DockStyle.Fill, AutoSize = false, Padding = new Padding(16, 14, 16, 4), BackColor = Theme.Bg };
        var title = Theme.Label("解除文件/文件夹占用", false, Theme.Text112);
        title.Location = new Point(16, 12);
        top.Controls.Add(title);

        _head.Text = _path;
        _head.AutoSize = false;
        _head.Dock = DockStyle.None;
        _head.Font = Theme.Text9;
        _head.ForeColor = Theme.SubText;
        _head.AutoEllipsis = true;
        _head.Location = new Point(16, 44);
        _head.Size = new Size(820, 20);
        top.Controls.Add(_head);

        _state.AutoSize = true;
        _state.Font = Theme.Bold9;
        _state.Location = new Point(16, 68);
        top.Controls.Add(_state);

        _hint.AutoSize = true;
        _hint.Font = Theme.Small;
        _hint.ForeColor = Theme.SubText;
        _hint.Location = new Point(16, 92);
        _hint.Text = "占用情况由 Windows Restart Manager 查询（与资源监视器同一口径，不需要管理员）。";
        top.Controls.Add(_hint);

        top.Height = 120;
        root.Controls.Add(top, 0, 0);

        // ---- 工具条 ----
        var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(12, 4, 12, 6), BackColor = Theme.Bg, WrapContents = false };
        _btnRescan = Theme.GhostButton("重新检测", 96);
        _btnRescan.Click += (s, e) => RunScan();
        _btnKill = Theme.DangerButton("结束选中进程", 130);
        _btnKill.Click += BtnKill_Click;
        _btnCopy = Theme.GhostButton("复制明细", 96);
        _btnCopy.Click += (s, e) => CopyDetail();
        _btnOpen = Theme.GhostButton("打开所在位置", 116);
        _btnOpen.Click += (s, e) => OpenLocation();
        var btnClose = Theme.GhostButton("关闭", 80);
        btnClose.Click += (s, e) => Close();

        bar.Controls.AddRange(new Control[] { _btnRescan, _btnKill, _btnCopy, _btnOpen, btnClose });
        root.Controls.Add(bar, 0, 1);

        // ---- 进程列表 ----
        var listHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(16, 0, 16, 8), BackColor = Theme.Bg };
        Theme.StyleListView(_list);
        _list.CheckBoxes = true;
        _list.MultiSelect = true;
        _list.Dock = DockStyle.Fill;
        _list.Columns.Add("进程", 160);
        _list.Columns.Add("PID", 66);
        _list.Columns.Add("类型", 116);
        _list.Columns.Add("服务 / 程序名", 240);
        _list.Columns.Add("能否结束", 200);
        listHost.Controls.Add(_list);
        root.Controls.Add(listHost, 0, 2);

        // ---- 底部说明 ----
        var foot = Theme.Label("说明：结束进程会强制关闭程序，未保存的内容会丢失。系统关键进程已被禁止结束（会蓝屏或掉会话）。", true);
        foot.Dock = DockStyle.Fill;
        foot.Padding = new Padding(16, 0, 16, 10);
        root.Controls.Add(foot, 0, 4);

        Shown += (s, e) => RunScan();
        KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) Close(); };
        if (_fromShell) FormClosed += (s, e) => Log.Info("[解除占用] 窗口关闭：" + _path);
    }

    private void RunScan()
    {
        _state.ForeColor = Theme.SubText;
        _state.Text = "正在查询占用进程…";
        _list.Items.Clear();
        Application.DoEvents();

        LockerScan scan;
        try { scan = RestartManager.Scan(_path); }
        catch (Exception ex)
        {
            _state.ForeColor = Theme.Danger;
            _state.Text = "查询失败：" + ex.Message;
            Log.Error("解除占用：查询失败 " + _path, ex);
            return;
        }
        _scan = scan;
        Render(scan);
    }

    private void Render(LockerScan scan)
    {
        var isDir = scan.IsDirectory;
        _head.Text = (isDir ? "[文件夹] " : "[文件] ") + scan.Target;
        var dirBusy = scan.DirectoryHandleFree == false;
        _state.Text = !scan.Exists ? "目标不存在" :
            scan.Lockers.Count > 0 ? $"被 {scan.Lockers.Count} 个进程占用" :
            dirBusy ? "文件夹本身被独占（进程名查不到，见下方说明）" :
            scan.ExclusiveOpenOk == false ? "没查到占用进程，但文件仍打不开（可能权限或内核独占）"
            : "当前没有被占用（可以独占打开）";
        _state.ForeColor = !scan.Exists ? Theme.Danger
            : scan.Lockers.Count == 0 && scan.ExclusiveOpenOk != false && !dirBusy ? Theme.Ok
            : Theme.Careful;

        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var l in scan.Lockers)
        {
            var item = new ListViewItem(l.ProcessName);
            item.SubItems.Add(l.Pid.ToString());
            item.SubItems.Add(l.AppTypeText);
            item.SubItems.Add(string.IsNullOrEmpty(l.ServiceName) ? l.AppName : l.ServiceName);
            item.SubItems.Add(l.CanKill ? "可以结束" : "禁止结束：" + l.BlockReason);
            item.Tag = l;
            item.Checked = l.CanKill;                 // 默认只勾可结束的
            item.ForeColor = l.CanKill ? Theme.Text : Theme.Danger;
            item.ToolTipText = string.IsNullOrEmpty(l.ExePath) ? l.Describe : l.Describe + "\n" + l.ExePath;
            _list.Items.Add(item);
        }
        _list.EndUpdate();
        _list.ShowItemToolTips = true;

        if (scan.Problems.Count > 0)
        {
            _hint.Text = string.Join("　", scan.Problems.Take(2));
            _hint.ForeColor = Theme.Careful;
        }
        else
        {
            _hint.ForeColor = Theme.SubText;
            _hint.Text = "占用情况由 Windows Restart Manager 查询（与资源监视器同一口径，不需要管理员）。" +
                (isDir ? $"文件夹会连同其中的 {scan.FilesChecked} 个文件一起查（有上限）。" : "");
        }

        _btnKill.Enabled = scan.Lockers.Any(l => l.CanKill);
        _list.Enabled = scan.Lockers.Count > 0;
    }

    private void BtnKill_Click(object? sender, EventArgs e)
    {
        var picked = _list.CheckedItems.Cast<ListViewItem>()
            .Select(i => i.Tag as LockerInfo)
            .Where(l => l != null && l.CanKill)
            .ToList();

        if (picked.Count == 0)
        {
            MessageBox.Show(this, "没有勾选可结束的进程。系统关键进程被禁止结束，界面上写着原因。",
                "解除占用", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var impacts = picked.Select(l => $"{l.ProcessName}（PID {l.Pid}）{l.AppTypeText}" +
            (string.IsNullOrEmpty(l.ServiceName) ? "" : " · 服务 " + l.ServiceName)).ToArray();

        var ok = DangerConfirmForm.Ask(this, "结束进程以解除占用",
            $"将强制结束 {picked.Count} 个进程，让它们释放对目标文件的占用：",
            impacts.Concat(new[]
            {
                "程序会被直接杀死，未保存的编辑内容会丢失，正在运行的任务会中断",
                "资源管理器（explorer）被结束后任务栏会消失，系统一般会自动重启它",
                "服务类进程被结束后，相关功能要重启服务才恢复"
            }).ToArray(),
            "我已了解会丢失未保存的数据，仍要结束这些进程");
        if (!ok) return;

        int done = 0;
        var fails = new List<string>();
        foreach (var l in picked)
        {
            try
            {
                using var p = Process.GetProcessById(l.Pid);
                p.Kill();
                p.WaitForExit(3000);
                done++;
                Log.Info($"[解除占用] 已结束 {l.ProcessName}（PID {l.Pid}），目标 {_path}");
            }
            catch (Exception ex)
            {
                fails.Add($"{l.ProcessName}（PID {l.Pid}）：{ex.Message}");
                Log.Warn($"[解除占用] 结束 {l.ProcessName}（PID {l.Pid}）失败：{ex.Message}");
            }
        }

        RunScan();   // 结束后重新查一次，看看是不是真的释放了

        var left = _scan?.Lockers.Count ?? 0;
        if (fails.Count == 0 && left == 0)
            MessageBox.Show(this, $"已结束 {done} 个进程，目标不再被占用。", "解除占用",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        else if (fails.Count == 0)
            MessageBox.Show(this, $"已结束 {done} 个进程，但仍有 {left} 个进程占着它（见列表）。", "解除占用",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        else
            MessageBox.Show(this, $"结束 {done} 个成功，{fails.Count} 个失败：\n\n" + string.Join("\n", fails.Take(8)) +
                (left > 0 ? $"\n\n仍有 {left} 个进程占着它。" : ""), "解除占用",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private void CopyDetail()
    {
        if (_scan == null) return;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("目标：" + _scan.Target);
        sb.AppendLine("类型：" + (_scan.IsDirectory ? "文件夹" : "文件"));
        sb.AppendLine("状态：" + _state.Text);
        sb.AppendLine("文件检查数：" + _scan.FilesChecked);
        foreach (var p in _scan.Problems) sb.AppendLine("问题：" + p);
        sb.AppendLine();
        foreach (var l in _scan.Lockers)
            sb.AppendLine($"{l.ProcessName}\t{l.Pid}\t{l.AppTypeText}\t{l.ServiceName}\t{(l.CanKill ? "可结束" : "禁止：" + l.BlockReason)}\t{l.ExePath}");
        try
        {
            Clipboard.SetText(sb.ToString());
            _hint.Text = "已复制到剪贴板。";
        }
        catch { }
    }

    private void OpenLocation()
    {
        try
        {
            var dir = Directory.Exists(_path) ? _path : Path.GetDirectoryName(_path);
            if (string.IsNullOrEmpty(dir)) return;
            if (File.Exists(_path)) Process.Start("explorer.exe", "/select,\"" + _path + "\"");
            else Process.Start("explorer.exe", "\"" + dir + "\"");
        }
        catch (Exception ex) { Log.Error("解除占用：打开位置失败", ex); }
    }
}
