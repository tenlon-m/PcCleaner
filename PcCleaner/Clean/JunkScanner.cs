using PcCleaner.Core;

namespace PcCleaner.Clean;

/// <summary>异步扫描各分类占用大小；所有 IO 都在后台线程，界面不卡。</summary>
public sealed class JunkScanner
{
    public async Task<List<JunkCategoryResult>> ScanAsync(IProgress<string> status, CancellationToken ct)
    {
        var categories = JunkCatalog.Build();
        var results = new JunkCategoryResult[categories.Count];
        int done = 0;

        // 最多 3 个分类同时扫：并发太多会把磁盘队列占满，别的模块（和整台电脑）都会跟着卡
        var gate = new SemaphoreSlim(3);
        var tasks = categories.Select((cat, index) => Task.Run(() =>
        {
            gate.Wait(ct);
            try
            {
                try { Thread.CurrentThread.Priority = ThreadPriority.BelowNormal; } catch { }
                results[index] = ScanOne(cat, ct);
                Log.Info($"[扫描] {cat.Name} = {Fmt.Size(results[index].Size)}（{results[index].FileCount} 个文件）");
            }
            catch (OperationCanceledException)
            {
                results[index] = new JunkCategoryResult { Category = cat, Error = "已取消" };
            }
            catch (Exception ex)
            {
                results[index] = new JunkCategoryResult { Category = cat, Error = ex.Message };
                Log.Warn($"[扫描] {cat.Name} 失败：{ex.Message}");
            }
            finally { gate.Release(); }

            var n = Interlocked.Increment(ref done);
            status?.Report($"正在扫描 {n}/{categories.Count}：{cat.Name}");
        }, ct)).ToArray();

        await Task.WhenAll(tasks);
        return results.Where(r => r != null).ToList();
    }

    /// <summary>单分类扫描（自检/CLI 用；界面走 ScanAsync）。</summary>
    public static JunkCategoryResult ScanCategory(JunkCategory cat, CancellationToken ct = default) => ScanOne(cat, ct);

    private static JunkCategoryResult ScanOne(JunkCategory cat, CancellationToken ct)
    {
        var result = new JunkCategoryResult { Category = cat };

        if (cat.IsRecycleBin)
        {
            var (size, count) = Native.QueryRecycleBin("C:\\");
            result.Size = size;
            result.FileCount = count;
            result.Resolved.Add(@"回收站（C 盘）");
            return result;
        }

        foreach (var pattern in cat.Patterns)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var target in PathUtil.ResolveTargets(pattern))
            {
                if (result.Resolved.Contains(target)) continue;
                result.Resolved.Add(target);
                // 用户排除名单：整块跳过，并在结果里记一笔（界面会写「已排除 N 处」）
                if (ExcludeList.IsExcluded(target))
                {
                    result.Excluded.Add(target);
                    continue;
                }
                var (size, count) = Measure(target, ct);
                result.Size += size;
                result.FileCount += count;
            }
        }
        return result;
    }

    private static (long size, long count) Measure(string path, CancellationToken ct)
    {
        long size = 0;
        long count = 0;
        if (ExcludeList.IsExcluded(path)) return (0, 0);
        // 单文件目标（如 C:\DumpStack.log.tmp）也要先过系统保护判断
        if (PathGuard.IsAdminUndeletable(path)) return (0, 0);
        try
        {
            var attr = File.GetAttributes(path);
            if (!attr.HasFlag(FileAttributes.Directory))
            {
                var fi = new FileInfo(path);
                return fi.Exists ? (fi.Length, 1) : (0, 0);
            }
        }
        catch { return (0, 0); }

        foreach (var file in PathUtil.SafeEnumerateFiles(path, ct))
        {
            try
            {
                // 管理员也删不掉的系统独占日志（如 waasmedic）不计入可清理体积，避免"能清 238MB 实际清不掉"
                if (PathGuard.IsAdminUndeletable(file)) continue;
                if (ExcludeList.IsExcluded(file)) continue;
                size += new FileInfo(file).Length;
                count++;
            }
            catch { }
        }
        return (size, count);
    }
}
