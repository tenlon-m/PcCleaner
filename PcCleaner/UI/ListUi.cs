using System.Windows.Forms;
using PcCleaner.Core;

namespace PcCleaner.UI;

/// <summary>列表右键菜单的统一构造与命中判断。</summary>
public static class ListUi
{
    public sealed class MenuItem
    {
        public string Text { get; init; } = string.Empty;
        public Action<ListView> Action { get; init; }
        public bool Bold { get; init; }
        public bool SeparatorBefore { get; init; }
        public Func<ListView, bool> EnabledWhen { get; init; }
    }

    public static ContextMenuStrip Build(params MenuItem[] items)
    {
        var menu = new ContextMenuStrip { Font = Theme.Text9, ShowImageMargin = false };
        foreach (var it in items)
        {
            if (it.SeparatorBefore) menu.Items.Add(new ToolStripSeparator());
            var mi = new ToolStripMenuItem(it.Text) { Font = it.Bold ? Theme.Bold9 : Theme.Text9 };
            mi.Click += (s, e) => it.Action?.Invoke(menu.SourceControl as ListView);
            menu.Items.Add(mi);
        }
        menu.Opening += (s, e) =>
        {
            var lv = menu.SourceControl as ListView;
            for (int i = 0; i < items.Length; i++)
            {
                var mi = menu.Items.OfType<ToolStripMenuItem>().ElementAtOrDefault(i);
                if (mi != null && items[i].EnabledWhen != null) mi.Enabled = items[i].EnabledWhen(lv);
            }
        };
        return menu;
    }

    /// <summary>右键时把光标下的行同时选中，符合 Windows 习惯。</summary>
    public static void SelectUnderCursor(ListView lv, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Right) return;
        var hit = lv.HitTest(e.Location);
        if (hit.Item == null) return;
        if (!hit.Item.Selected)
        {
            lv.SelectedItems.Clear();
            hit.Item.Selected = true;
            hit.Item.Focused = true;
        }
    }

    public static ListViewItem Focused(ListView lv)
        => lv?.FocusedItem ?? (lv != null && lv.SelectedItems.Count > 0 ? lv.SelectedItems[0] : null);

    /// <summary>打开某条目的所在文件夹：路径可能是文件、目录，或“回收站”。</summary>
    public static void OpenLocation(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (path.StartsWith("回收站", StringComparison.Ordinal))
        {
            ShellUtil.OpenRecycleBin();
            return;
        }
        ShellUtil.OpenFolder(path);
    }

    public static void EnsureVerticalScroll(ListView lv)
    {
        lv.Scrollable = true;
    }
}
