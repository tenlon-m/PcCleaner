using System.Windows.Forms;
using PcCleaner.Core;
using PcCleaner.Migrate;

namespace PcCleaner.UI;

/// <summary>迁移记录与一键回滚。</summary>
public sealed class RollbackForm : Form
{
    private readonly MainForm _host;
    private readonly ListView _list = new();
    private readonly Label _phase = new();
    private readonly Button _btnRollback;
    private readonly Button _btnRefresh;
    private bool _busy;

    public RollbackForm(MainForm host)
    {
        _host = host;
        Text = "迁移记录 / 一键回滚";
        ClientSize = new Size(980, 520);
        MinimumSize = new Size(820, 420);
        StartPosition = FormStartPosition.CenterParent;
        Font = Theme.Text9;
        BackColor = Theme.Bg;

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(12) };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 44f));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 46f));

        var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        _btnRollback = Theme.DangerButton("回滚选中项", 120, 32);
        _btnRollback.Click += async (s, e) => await RollbackSelectedAsync();
        _btnRefresh = Theme.GhostButton("刷新", 80, 32);
        _btnRefresh.Click += (s, e) => Reload();
        var btnLog = Theme.GhostButton("打开日志", 100, 32);
        btnLog.Click += (s, e) => OpenFolder(Log.Dir);
        bar.Controls.Add(_btnRollback);
        bar.Controls.Add(_btnRefresh);
        bar.Controls.Add(btnLog);
        var tip = Theme.Label("回滚 = 删除原位置的目录联结，把数据从目标盘搬回 C 盘", true);
        tip.Margin = new Padding(14, 10, 0, 0);
        bar.Controls.Add(tip);
        root.Controls.Add(bar, 0, 0);

        Theme.StyleListView(_list);
        _list.Dock = DockStyle.Fill;
        _list.Columns.Add("时间", 140);
        _list.Columns.Add("类型", 100);
        _list.Columns.Add("大小", 90);
        _list.Columns.Add("原路径", 300);
        _list.Columns.Add("迁移到", 260);
        _list.Columns.Add("状态", 90);
        root.Controls.Add(_list, 0, 1);

        _phase.AutoSize = true;
        _phase.Font = Theme.Small;
        _phase.ForeColor = Theme.SubText;
        _phase.Text = "选择一条 Active 记录回滚";
        _phase.Margin = new Padding(2, 12, 0, 0);
        root.Controls.Add(_phase, 0, 2);

        Controls.Add(root);
        Reload();
    }

    private void Reload()
    {
        var store = MigrationStore.Load();
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var r in store.Records)
        {
            var li = new ListViewItem(r.CreatedAt.ToString("yyyy-MM-dd HH:mm"));
            li.SubItems.Add(r.KindText);
            li.SubItems.Add(Fmt.Size(r.Size));
            li.SubItems.Add(r.SourcePath);
            li.SubItems.Add(r.TargetPath);
            li.SubItems.Add(r.Status);
            li.Tag = r;
            if (r.Status != "Active") li.ForeColor = Theme.SubText;
            _list.Items.Add(li);
        }
        _list.EndUpdate();
        _phase.Text = $"共 {store.Records.Count} 条记录，其中 {store.Records.Count(r => r.Status == "Active")} 条可回滚";
    }

    private async Task RollbackSelectedAsync()
    {
        if (_busy) return;
        if (_list.SelectedItems.Count == 0)
        {
            MessageBox.Show(this, "请先选择一条迁移记录。", "提示");
            return;
        }

        var record = (MigrationRecord)_list.SelectedItems[0].Tag;
        if (record.Status != "Active")
        {
            MessageBox.Show(this, "该记录状态为 " + record.Status + "，无法回滚。", "提示");
            return;
        }

        var confirm = MessageBox.Show(this,
            $"将把数据搬回：\n{record.TargetPath}\n→ {record.SourcePath}\n\n" +
            "回滚前请先退出相关程序，过程中不要关闭本程序。是否继续？",
            "确认回滚", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
        if (confirm != DialogResult.OK) return;

        _busy = true;
        _btnRollback.Enabled = false;
        var migrator = new Migrator();
        try
        {
            var progress = new Progress<string>(s => _phase.Text = s);
            await migrator.RollbackAsync(record, progress, CancellationToken.None);
            MessageBox.Show(this, "回滚完成，数据已搬回原位置。", "完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
            _host.RefreshDiskInfo();
            Reload();
        }
        catch (Exception ex)
        {
            Log.Error("回滚失败", ex);
            MessageBox.Show(this, "回滚失败：" + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            _phase.Text = "回滚失败：" + ex.Message;
        }
        finally
        {
            _busy = false;
            _btnRollback.Enabled = true;
        }
    }

    private static void OpenFolder(string dir)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "\"" + dir + "\"") { UseShellExecute = true }); }
        catch { }
    }
}
