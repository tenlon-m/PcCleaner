using PcCleaner.Core;

namespace PcCleaner.Migrate;

/// <summary>空间图里的一块：一个子目录或一个文件，带占父目录的比例。</summary>
public sealed class SizeNode
{
    public string Name { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public long Size { get; set; }
    public bool IsDir { get; set; }
    /// <summary>相对父目录的占比（0~1），画色块宽度用。</summary>
    public double Share { get; set; }
    /// <summary>命中排除名单：只显示、不参与清理/迁移。</summary>
    public bool Excluded { get; set; }

    public string SizeText => Fmt.Size(Size);
    public string PercentText => (Share * 100).ToString("0.0") + "%";
}

/// <summary>
/// 目录级空间分布：把一个目录下的直接子项按占用大小排出来，供 Treemap 与下钻列表用。
/// 只统计一级子项（再深的等用户点进去），所以刷新很快；每个子项内部仍走 PathUtil.Measure，
/// 遇到联结不跟进（只记 Links），不会因为某个链接绕回根目录而无限递归。
/// </summary>
public static class DirSizeMap
{
    /// <summary>最多列这么多项，剩下的合并成「其它（N 项）」，避免几千个文件夹把图糊成一片。</summary>
    public const int MaxItems = 120;

    public static async Task<List<SizeNode>> ScanAsync(string dir, CancellationToken ct, IProgress<string> status = null)
    {
        var root = PathUtil.Norm(dir);
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            throw new InvalidOperationException("目录不存在：" + dir);

        var dirs = new List<string>();
        var files = new List<string>();
        try
        {
            dirs.AddRange(Directory.GetDirectories(root));
            files.AddRange(Directory.GetFiles(root));
        }
        catch (Exception ex) { Log.Warn($"列出 {root} 失败：{ex.Message}"); }

        var nodes = new List<SizeNode>();
        int done = 0, total = dirs.Count + files.Count;
        var gate = new SemaphoreSlim(4);      // 并行度别太高：磁盘是共享资源，开太多反而慢
        var tasks = new List<Task>();

        foreach (var d in dirs)
        {
            ct.ThrowIfCancellationRequested();
            await gate.WaitAsync(ct);
            tasks.Add(Task.Run(() =>
            {
                try
                {
                    try { Thread.CurrentThread.Priority = ThreadPriority.BelowNormal; } catch { }
                    var stat = PathUtil.Measure(d, ct);
                    lock (nodes)
                        nodes.Add(new SizeNode
                        {
                            Name = Path.GetFileName(d.TrimEnd('\\')),
                            FullPath = d,
                            Size = stat.Size,
                            IsDir = true,
                            Excluded = ExcludeList.IsExcluded(d)
                        });
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { Log.Warn($"统计 {d} 失败：{ex.Message}"); }
                finally
                {
                    gate.Release();
                    status?.Report($"已统计 {Interlocked.Increment(ref done)}/{total}");
                }
            }, ct));
        }

        foreach (var f in files)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var fi = new FileInfo(f);
                if (!fi.Exists) continue;
                nodes.Add(new SizeNode
                {
                    Name = fi.Name,
                    FullPath = f,
                    Size = fi.Length,
                    IsDir = false,
                    Excluded = ExcludeList.IsExcluded(f)
                });
            }
            catch { }
            status?.Report($"已统计 {Interlocked.Increment(ref done)}/{total}");
        }

        await Task.WhenAll(tasks);

        var ordered = nodes.OrderByDescending(n => n.Size).ToList();
        long totalSize = ordered.Sum(n => n.Size);
        if (ordered.Count > MaxItems)
        {
            var rest = ordered.Skip(MaxItems).ToList();
            ordered = ordered.Take(MaxItems).ToList();
            ordered.Add(new SizeNode
            {
                Name = $"其它（{rest.Count} 项）",
                FullPath = "",
                Size = rest.Sum(n => n.Size),
                IsDir = false,
                Excluded = false
            });
        }
        foreach (var n in ordered) n.Share = totalSize > 0 ? (double)n.Size / totalSize : 0;
        return ordered;
    }

    /// <summary>盘符列表（有空间的固定盘），给空间分析的根选择用。</summary>
    public static List<string> Drives()
    {
        var list = new List<string>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
                if (d.IsReady && d.DriveType == DriveType.Fixed) list.Add(d.RootDirectory.FullName);
        }
        catch { }
        return list;
    }
}
