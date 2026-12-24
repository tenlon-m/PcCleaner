using System.Windows.Forms;
using PcCleaner.Clean;
using PcCleaner.Core;

namespace PcCleaner.UI;

/// <summary>【重复文件】页：先按大小、再按文件头、最后整文件哈希比对，确认后删除多余副本。</summary>
public sealed class DuplicatePage : ToolPageBase
{
    private readonly ListView _groups = new();
    private readonly ListView _files = new();
    private readonly NumericUpDown _minSize = new();
    private readonly Label _rootsLabel = new();
    private readonly DuplicateFinder _finder = new();
    private readonly List<string> _roots = new();

    private List<DuplicateGroup> _result = new();
    private bool _busy;

    public DuplicatePage(MainForm host) : base(host,
        "重复文件查找",
        "找出内容完全相同的文件（同一个安装包、同一张照片存了多份）。先按大小筛，再比对文件头，最后整文件哈希确认，三步都一致才算重复。",
        "提示：删除前请看清路径；每组最早的那个文件默认当作「原件」不勾选，只勾选要删的多余副本。")
    {
        _roots.AddRange(DefaultRoots());
        if (host.Cfg.DuplicateRoots is { Count: > 0 }) _roots = host.Cfg.DuplicateRoots.Distinct().ToList();

        var split = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = Theme.Bg };
        split.RowStyles.Add(new RowStyle(SizeType.Absolute, 26f));
        split.RowStyles.Add(new RowStyle(SizeType.Percent, 42f));
        split.RowStyles.Add(new RowStyle(SizeType.Percent, 58f));

        _rootsLabel.AutoSize = true;
        _rootsLabel.Font = Theme.Small;
        _rootsLabel.ForeColor = Theme.SubText;
        _rootsLabel.AutoEllipsis = true;
        split.Controls.Add(_rootsLabel, 0, 0);

        Theme.StyleListView(_groups);
        _groups.Dock = DockStyle.Fill;
        _groups.Columns.Add("文件名", 260);
        _groups.Columns.Add("份数", 70);
        _groups.Columns.Add("单份大小", 110);
        _groups.Columns.Add("可释放", 110);
        _groups.Columns.Add("位置示例", 470);
        _groups.SelectedIndexChanged += (s, e) => ShowFiles();
        _groups.MouseDown += (s, e) => ListUi.SelectUnderCursor(_groups, e);
        _groups.ContextMenuStrip = ListUi.Build(
            new ListUi.MenuItem
            {
                Text = "打开所在文件夹", Bold = true,
                Action = lv =>
                {
                    var g = ListUi.Focused(lv)?.Tag as DuplicateGroup;
                    if (g?.Files.Count > 0) ListUi.OpenLocation(g.Files[0].Path);
                },
                EnabledWhen = lv => ListUi.Focused(lv) != null
            });
        split.Controls.Add(_groups, 0, 1);

        Theme.StyleListView(_files);
        _files.CheckBoxes = true;
        _files.Dock = DockStyle.Fill;
        _files.Columns.Add("文件路径", 620);
        _files.Columns.Add("大小", 100);
        _files.Columns.Add("修改时间", 150);
        _files.Columns.Add("说明", 120);
        _files.MouseDown += (s, e) => ListUi.SelectUnderCursor(_files, e);
        _files.ContextMenuStrip = ListUi.Build(
            new ListUi.MenuItem
            {
                Text = "打开所在文件夹", Bold = true,
                Action = lv =>
                {
                    var f = ListUi.Focused(lv)?.Tag as DuplicateFile;
                    if (f != null) ListUi.OpenLocation(f.Path);
                },
                EnabledWhen = lv => ListUi.Focused(lv) != null
            },
            new ListUi.MenuItem
            {
                Text = "复制完整路径",
                Action = lv =>
                {
                    var f = ListUi.Focused(lv)?.Tag as DuplicateFile;
                    if (f != null) { try { Clipboard.SetText(f.Path); } catch { } }
                },
                EnabledWhen = lv => ListUi.Focused(lv) != null
            },
            new ListUi.MenuItem { Text = "勾选全部副本（保留原件）", Action = lv => CheckAllCopies(), EnabledWhen = lv => lv.Items.Count > 1 },
            new ListUi.MenuItem { Text = "全部取消勾选", Action = lv => { foreach (ListViewItem i in lv.Items) i.Checked = false; }, EnabledWhen = lv => lv.Items.Count > 0 });
        split.Controls.Add(_files, 0, 2);
        Body.Controls.Add(split);

        AddButton("选择目录…", (s, e) => PickRoots(), width: 100);
        AddButton("开始扫描", async (s, e) => await ScanAsync(), primary: true, width: 100);
        AddButton("删除勾选项", (s, e) => DeleteChecked(), width: 110, danger: true);
        AddToolbarLabel("最小文件");
        _minSize.Width = 80;
        _minSize.Minimum = 1;
        _minSize.Maximum = 1024 * 20;
        _minSize.Value = Math.Clamp(host.Cfg.DuplicateMinSizeMB <= 0 ? 1 : host.Cfg.DuplicateMinSizeMB, 1, 1024 * 20);
        _minSize.Margin = new Padding(0, 4, 4, 0);
        Toolbar.Controls.Add(_minSize);
        AddToolbarLabel("MB");

        RefreshRootsLabel();
    }

    private static IEnumerable<string> DefaultRoots()
    {
        foreach (var f in new[]
                 {
                     Environment.SpecialFolder.MyDocuments,
                     Environment.SpecialFolder.MyPictures,
                     Environment.SpecialFolder.MyMusic,
                     Environment.SpecialFolder.MyVideos
                 })
        {
            var p = Environment.GetFolderPath(f);
            if (!string.IsNullOrEmpty(p) && Directory.Exists(p)) yield return p;
        }
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var sub in new[] { "Downloads", "Desktop" })
        {
            var p = Path.Combine(user, sub);
            if (Directory.Exists(p)) yield return p;
        }
    }

    private void RefreshRootsLabel()
    {
        _rootsLabel.Text = _roots.Count == 0
            ? "未选择扫描目录（点【选择目录…】添加）"
            : "扫描范围：" + string.Join("　|　", _roots);
    }

    private void PickRoots()
    {
        using var dlg = new FolderBrowserDialog { Description = "选择要查找重复文件的目录（可多次添加）" };
        if (dlg.ShowDialog(FindForm()) != DialogResult.OK) return;
        if (!_roots.Contains(dlg.SelectedPath)) _roots.Add(dlg.SelectedPath);
        Host.Cfg.DuplicateRoots = _roots.ToList();
        Host.Cfg.Save();
        RefreshRootsLabel();
    }

    private async Task ScanAsync()
    {
        if (_busy) return;
        if (_roots.Count == 0)
        {
            MessageBox.Show(FindForm(), "请先选择要扫描的目录。", "提示");
            return;
        }

        var job = Host.BeginJob("重复文件扫描");
        if (job == null) return;

        _busy = true;
        _groups.Items.Clear();
        _files.Items.Clear();
        _result.Clear();
        Host.Cfg.DuplicateMinSizeMB = (int)_minSize.Value;
        Host.Cfg.Save();

        try
        {
            long minBytes = (long)_minSize.Value * 1024 * 1024;
            var progress = new Progress<string>(s => Say(s));
            var result = await _finder.ScanAsync(_roots, minBytes, progress, job.Cts.Token);
            _result = result;

            _groups.BeginUpdate();
            foreach (var g in result)
            {
                var li = new ListViewItem(g.Name);
                li.SubItems.Add(g.Files.Count + " 份");
                li.SubItems.Add(Fmt.Size(g.Size));
                li.SubItems.Add(Fmt.Size(g.Wasted));
                li.SubItems.Add(Path.GetDirectoryName(g.Files[0].Path));
                li.Tag = g;
                _groups.Items.Add(li);
            }
            _groups.EndUpdate();

            if (_groups.Items.Count > 0) _groups.Items[0].Selected = true;
            Say($"完成：{result.Count} 组重复，可释放 {Fmt.Size(result.Sum(g => g.Wasted))}");
        }
        catch (OperationCanceledException) { Say("已取消"); }
        catch (Exception ex)
        {
            Log.Error("重复文件扫描失败", ex);
            Say("扫描失败：" + ex.Message, true);
        }
        finally
        {
            _busy = false;
            Host.EndJob(job);
        }
    }

    private void ShowFiles()
    {
        _files.BeginUpdate();
        _files.Items.Clear();
        var g = _groups.SelectedItems.Count > 0 ? _groups.SelectedItems[0].Tag as DuplicateGroup : null;
        if (g != null)
        {
            foreach (var f in g.Files)
            {
                var li = new ListViewItem(f.Path);
                li.SubItems.Add(Fmt.Size(f.Size));
                li.SubItems.Add(f.Modified.ToString("yyyy-MM-dd HH:mm"));
                li.SubItems.Add(f.IsOriginal ? "原件（默认保留）" : "副本");
                li.Tag = f;
                li.Checked = false;
                _files.Items.Add(li);
            }
        }
        _files.EndUpdate();
    }

    private void CheckAllCopies()
    {
        foreach (ListViewItem li in _files.Items)
        {
            var f = li.Tag as DuplicateFile;
            li.Checked = f != null && !f.IsOriginal;
        }
    }

    private void DeleteChecked()
    {
        if (_busy) return;
        var files = _files.CheckedItems.Cast<ListViewItem>().Select(i => i.Tag as DuplicateFile).Where(f => f != null).ToList();
        if (files.Count == 0)
        {
            MessageBox.Show(FindForm(), "请先勾选要删除的副本。", "提示");
            return;
        }

        long total = files.Sum(f => f.Size);

        // 硬校验：任何一组重复文件都不能被整组删光，至少要留一个副本
        var deleteSet = new HashSet<DuplicateFile>(files);
        var wiped = _groups.Items.Cast<ListViewItem>()
            .Select(i => i.Tag as DuplicateGroup)
            .Where(g => g != null && g.Files.Count > 0 && g.Files.All(deleteSet.Contains))
            .ToList();
        if (wiped.Count > 0)
        {
            MessageBox.Show(FindForm(),
                $"有 {wiped.Count} 组重复文件被整组勾选，这样会把该文件的所有副本都删掉：\n\n" +
                string.Join("\n", wiped.Take(5).Select(g => "· " + g.Files[0].Path)) +
                "\n\n每组至少要保留一个文件，请取消其中一项后再删。",
                "已阻止：每组至少保留一个", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var impacts = new List<string>
        {
            $"将永久删除 {files.Count} 个文件，释放约 {Fmt.Size(total)}",
            "直接删除，不进回收站，删除后无法用本程序恢复",
            "下面列出前几个，请确认路径不是你要保留的那份："
        };
        impacts.AddRange(files.Take(5).Select(f => "  " + f.Path));
        if (files.Count > 5) impacts.Add($"  … 等共 {files.Count} 个");

        if (!DangerConfirmForm.Ask(FindForm(), "删除重复文件",
                $"即将删除 {files.Count} 个重复副本（{Fmt.Size(total)}）", impacts.ToArray()))
            return;

        var rows = new List<(string key, string value)>();
        int ok = 0, fail = 0;
        foreach (var f in files)
        {
            if (PathUtil.DeleteFileSafe(f.Path, out var err)) { ok++; rows.Add((f.Path, "已删除")); }
            else { fail++; rows.Add((f.Path, "失败：" + err)); }
        }

        ResultDialog.Show(FindForm(), "删除结果",
            $"成功 {ok} 个，失败 {fail} 个，释放约 {Fmt.Size(files.Where(f => !File.Exists(f.Path)).Sum(f => f.Size))}。",
            rows, "文件", "结果");

        var g = _groups.SelectedItems.Count > 0 ? _groups.SelectedItems[0].Tag as DuplicateGroup : null;
        if (g != null)
        {
            g.Files.RemoveAll(f => files.Contains(f));
            if (g.Files.Count < 2)
            {
                foreach (ListViewItem li in _groups.Items.Cast<ListViewItem>().ToList())
                    if (ReferenceEquals(li.Tag, g)) _groups.Items.Remove(li);
            }
        }
        ShowFiles();
        Say($"删除完成：成功 {ok}，失败 {fail}");
    }
}
