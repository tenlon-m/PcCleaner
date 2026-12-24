using System.Windows.Forms;
using PcCleaner.Clean;
using PcCleaner.Core;

namespace PcCleaner.UI;

/// <summary>【右键菜单】页：管理资源管理器右键菜单里的第三方项，用 LegacyDisable 切换启用状态。</summary>
public sealed class ContextMenuPage : ToolPageBase
{
    private readonly ListView _list = new();
    private List<ShellMenuItem> _items = new();
    private bool _busy;

    public ContextMenuPage(MainForm host) : base(host,
        "右键菜单管理",
        "管理资源管理器右键菜单里的第三方项（解压、上传网盘、看图工具等）。禁用只是加一个系统认可的标记，不改命令，随时恢复。",
        "提示：禁用后重新打开资源管理器（或在任务管理器里重启 explorer.exe）才会生效；系统自带项（打开、复制等）不会出现在这里。")
    {
        Theme.StyleListView(_list);
        _list.MultiSelect = true;
        _list.Dock = DockStyle.Fill;
        _list.Columns.Add("菜单名称", 230);
        _list.Columns.Add("作用范围", 130);
        _list.Columns.Add("状态", 100);
        _list.Columns.Add("注册表位置", 330);
        _list.Columns.Add("命令", 420);
        _list.MouseDown += (s, e) => ListUi.SelectUnderCursor(_list, e);
        _list.ContextMenuStrip = ListUi.Build(
            new ListUi.MenuItem
            {
                Text = "禁用选中项", Bold = true,
                Action = lv => SetSelected(false),
                EnabledWhen = lv => !_busy && lv.SelectedItems.Count > 0
            },
            new ListUi.MenuItem
            {
                Text = "启用选中项", Bold = true,
                Action = lv => SetSelected(true),
                EnabledWhen = lv => !_busy && lv.SelectedItems.Count > 0
            },
            new ListUi.MenuItem
            {
                Text = "复制注册表路径", SeparatorBefore = true,
                Action = lv =>
                {
                    var it = FocusedOf(lv);
                    if (it == null) return;
                    try { Clipboard.SetText(it.HiveName + "\\" + it.RegistryPath); } catch { }
                },
                EnabledWhen = lv => FocusedOf(lv) != null
            },
            new ListUi.MenuItem { Text = "刷新列表", Action = lv => Refresh_(), EnabledWhen = lv => !_busy });
        Body.Controls.Add(_list);

        AddButton("刷新列表", (s, e) => Refresh_(), primary: true, width: 100);
        AddButton("禁用选中项", (s, e) => SetSelected(false), width: 110);
        AddButton("启用选中项", (s, e) => SetSelected(true), width: 110);
        AddButton("重启资源管理器", (s, e) => RestartExplorer(), width: 128);
    }

    private static ShellMenuItem FocusedOf(ListView lv) => ListUi.Focused(lv)?.Tag as ShellMenuItem;

    public void Refresh_()
    {
        try
        {
            _items = ContextMenuManager.Scan(CancellationToken.None);
            _list.BeginUpdate();
            _list.Items.Clear();
            foreach (var it in _items)
            {
                var li = new ListViewItem(it.Name);
                li.SubItems.Add(it.Scope);
                li.SubItems.Add(it.StatusText);
                li.SubItems.Add(it.HiveName + "\\" + it.RegistryPath);
                li.SubItems.Add(it.Command);
                li.Tag = it;
                if (it.Disabled) li.ForeColor = Theme.SubText;
                _list.Items.Add(li);
            }
            _list.EndUpdate();
            Say($"共 {_items.Count} 个第三方菜单项（已禁用 {_items.Count(i => i.Disabled)}）");
        }
        catch (Exception ex)
        {
            Log.Error("读取右键菜单失败", ex);
            Say("读取右键菜单失败：" + ex.Message, true);
        }
    }

    private void SetSelected(bool enable)
    {
        if (_busy) return;
        var items = _list.SelectedItems.Cast<ListViewItem>().Select(i => i.Tag as ShellMenuItem).Where(i => i != null).ToList();
        if (items.Count == 0) return;

        _busy = true;
        int ok = 0;
        var errors = new List<string>();
        foreach (var it in items)
        {
            if (ContextMenuManager.SetEnabled(it, enable, out var err)) ok++;
            else errors.Add(it.Name + "：" + err);
        }
        _busy = false;

        Refresh_();
        Say($"{(enable ? "启用" : "禁用")}成功 {ok} 项" + (errors.Count > 0 ? $"，失败 {errors.Count} 项" : ""));
        if (errors.Count > 0)
            MessageBox.Show(FindForm(), "部分菜单项处理失败：\n\n" + string.Join("\n", errors), "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private void RestartExplorer()
    {
        var r = MessageBox.Show(FindForm(),
            "重启资源管理器会关闭所有文件夹窗口，任务栏会闪一下后自动恢复。是否继续？",
            "重启资源管理器", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
        if (r != DialogResult.OK) return;

        try
        {
            foreach (var p in System.Diagnostics.Process.GetProcessesByName("explorer"))
            {
                try { p.Kill(); } catch { }
            }
            System.Threading.Thread.Sleep(800);
            ShellUtil.Start("explorer.exe", "");
            Say("资源管理器已重启，右键菜单改动现在生效");
        }
        catch (Exception ex) { Say("重启资源管理器失败：" + ex.Message, true); }
    }
}
