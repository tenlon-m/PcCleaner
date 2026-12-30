using System.Windows.Forms;
using PcCleaner.Core;

namespace PcCleaner.UI;

/// <summary>
/// 排除名单管理（白名单）：加进来的路径，垃圾清理不删、C 盘瘦身不列、迁移拒收。
/// 这是"通用规则扫出来的东西我要留一手"的出口，比整类不勾细得多。
/// </summary>
public sealed class ExcludeDialog : Form
{
    private readonly ListView _list = new();
    private readonly Label _phase = new();

    public ExcludeDialog()
    {
        Text = "排除名单（永不清理 / 永不迁移）";
        ClientSize = new Size(920, 560);
        MinimumSize = new Size(760, 460);
        StartPosition = FormStartPosition.CenterParent;
        Font = Theme.Text9;
        BackColor = Theme.Bg;

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(12) };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 56f));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 40f));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 44f));

        var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        var btnDir = Theme.PrimaryButton("添加文件夹…", 130, 32);
        btnDir.Click += (s, e) => AddFolder();
        var btnFile = Theme.PrimaryButton("添加文件…", 118, 32);
        btnFile.Click += (s, e) => AddFiles();
        var btnDel = Theme.DangerButton("移除选中", 104, 32);
        btnDel.Click += (s, e) => RemoveSelected();
        var btnOpen = Theme.GhostButton("打开位置", 96, 32);
        btnOpen.Click += (s, e) => OpenSelected();
        var btnClear = Theme.GhostButton("清空名单", 96, 32);
        btnClear.Click += (s, e) => ClearAll();
        bar.Controls.Add(btnDir);
        bar.Controls.Add(btnFile);
        bar.Controls.Add(btnDel);
        bar.Controls.Add(btnOpen);
        bar.Controls.Add(btnClear);
        root.Controls.Add(bar, 0, 0);

        var tip = Theme.Label(
            "名单里的路径：垃圾清理会跳过、C 盘瘦身列表里不出现、迁移会直接拒绝。加目录会连它下面的所有文件一起保护；" +
            "分区根（C:\\）不允许加入。", true);
        tip.Dock = DockStyle.Fill;
        tip.Padding = new Padding(2, 4, 2, 0);
        root.Controls.Add(tip, 0, 1);

        Theme.StyleListView(_list);
        _list.Dock = DockStyle.Fill;
        _list.Columns.Add("路径", 700);
        _list.Columns.Add("类型", 90);
        _list.Columns.Add("存在", 70);
        _list.DoubleClick += (s, e) => OpenSelected();
        root.Controls.Add(_list, 0, 2);

        _phase.AutoSize = true;
        _phase.Font = Theme.Small;
        _phase.ForeColor = Theme.SubText;
        _phase.Margin = new Padding(2, 12, 0, 0);
        root.Controls.Add(_phase, 0, 3);

        Controls.Add(root);
        Reload();
    }

    private void Reload()
    {
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var p in ExcludeList.Roots)
        {
            bool exists = Directory.Exists(p) || File.Exists(p);
            var li = new ListViewItem(p);
            li.SubItems.Add(Directory.Exists(p) ? "文件夹" : "文件");
            li.SubItems.Add(exists ? "是" : "已不存在");
            if (!exists) li.ForeColor = Theme.SubText;
            li.Tag = p;
            _list.Items.Add(li);
        }
        _list.EndUpdate();
        _phase.Text = ExcludeList.Count == 0
            ? "名单为空：清理与瘦身会按规则全量处理"
            : $"共 {ExcludeList.Count} 条排除项";
    }

    private void AddFolder()
    {
        using var dlg = new FolderBrowserDialog { Description = "选择要永久保护的文件夹（它下面所有内容都不会被清理/迁移）", UseDescriptionForTitle = true };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        if (!ExcludeList.Add(dlg.SelectedPath, out var err))
        {
            MessageBox.Show(this, err, "没有加入", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        Reload();
    }

    private void AddFiles()
    {
        using var dlg = new OpenFileDialog { Title = "选择要永久保护的文件", Multiselect = true, CheckFileExists = true };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        var (added, errors) = ExcludeList.AddMany(dlg.FileNames);
        Reload();
        if (errors.Count > 0)
            MessageBox.Show(this, $"已加入 {added} 个，{errors.Count} 个未加入：\n" + string.Join("\n", errors.Take(8)),
                "部分未加入", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private void RemoveSelected()
    {
        if (_list.SelectedItems.Count == 0) { MessageBox.Show(this, "请先选中要移除的排除项。", "提示"); return; }
        int n = 0;
        foreach (ListViewItem li in _list.SelectedItems) if (ExcludeList.Remove((string)li.Tag)) n++;
        Reload();
        _phase.Text = $"已移除 {n} 条；移除后这些路径会重新参与清理与瘦身扫描";
    }

    private void ClearAll()
    {
        if (ExcludeList.Count == 0) return;
        if (MessageBox.Show(this, $"将清空全部 {ExcludeList.Count} 条排除项，之后这些路径会重新参与清理与瘦身。是否继续？",
                "确认清空", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
        ExcludeList.Clear();
        Reload();
    }

    private void OpenSelected()
    {
        if (_list.SelectedItems.Count == 0) return;
        var p = (string)_list.SelectedItems[0].Tag;
        try
        {
            if (File.Exists(p))
                System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + p + "\"");
            else if (Directory.Exists(p))
                System.Diagnostics.Process.Start("explorer.exe", "\"" + p + "\"");
        }
        catch { }
    }

    /// <summary>列表右键「从此处排除」：不弹窗，直接加并给出结果。</summary>
    public static void QuickAdd(IWin32Window owner, IEnumerable<string> paths, string what = "该路径")
    {
        var list = paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count == 0) return;

        var preview = string.Join("\n", list.Take(6).Select(p => "· " + p)) + (list.Count > 6 ? $"\n… 等共 {list.Count} 项" : "");
        var r = MessageBox.Show(owner,
            $"把下面这些路径加入排除名单？\n\n{preview}\n\n加入后：垃圾清理会跳过它们、C 盘瘦身列表里不再出现、迁移会拒绝。" +
            "（可随时在「设置 → 排除名单」里移除）",
            "排除" + what, MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
        if (r != DialogResult.OK) return;

        var (added, errors) = ExcludeList.AddMany(list);
        var msg = $"已排除 {added} 项";
        if (errors.Count > 0) msg += $"，{errors.Count} 项未加入：\n" + string.Join("\n", errors.Take(5));
        MessageBox.Show(owner, msg, "完成", MessageBoxButtons.OK,
            errors.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
    }
}
