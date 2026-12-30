using PcCleaner.Core;

namespace PcCleaner.Clean;

public sealed class CleanProgress
{
    public string Category { get; set; } = string.Empty;
    /// <summary>当前正在删除的文件（界面用来显示“正在清理 xxx”）。</summary>
    public string CurrentFile { get; set; } = string.Empty;
    /// <summary>当前正在处理的分类序号 / 总分类数（从 1 开始）。</summary>
    public int CategoryIndex { get; set; }
    public int CategoryCount { get; set; }
    public long DeletedBytes { get; set; }
    public long DeletedFiles { get; set; }
    public long SkippedFiles { get; set; }
}

public sealed class CleanSummary
{
    public long DeletedBytes { get; set; }
    public long DeletedFiles { get; set; }
    public long SkippedFiles { get; set; }
    /// <summary>因文件被占用而跳过</summary>
    public long SkippedBusy { get; set; }
    /// <summary>因权限不足（系统保护）而跳过</summary>
    public long SkippedDenied { get; set; }
    public bool RecycleEmptied { get; set; }
    public long RecycleBytes { get; set; }
    public List<string> Errors { get; } = new();
    public List<string> Details { get; } = new();
}

/// <summary>执行清理：占用 / 无权限的文件跳过并写日志，绝不强制删除。</summary>
public sealed class JunkCleaner
{
    private sealed class Ctx
    {
        public long Bytes;
        public long Files;
        public long Skipped;
        public long SkippedBusy;
        public long SkippedDenied;
        public int CatIndex;
        public int CatCount;
        public string CatName = string.Empty;
        public string LastFile = string.Empty;
        public int SinceReport;
        public readonly List<string> Errors = new();
    }

    public Task<CleanSummary> CleanAsync(IReadOnlyList<JunkCategoryResult> selected,
        IProgress<CleanProgress> progress, CancellationToken ct)
        => Task.Run(() => CleanCore(selected, progress, ct), ct);

    private CleanSummary CleanCore(IReadOnlyList<JunkCategoryResult> selected,
        IProgress<CleanProgress> progress, CancellationToken ct)
    {
        var sum = new CleanSummary();
        var ctx = new Ctx();
        ctx.CatCount = selected.Count;

        int catIndex = 0;
        foreach (var item in selected)
        {
            ct.ThrowIfCancellationRequested();
            var cat = item.Category;
            // “仅提示”的分类永不删除（安全兜底，正常界面也勾不上）
            if (cat.ReportOnly) { Log.Info($"[清理] 跳过仅提示分类：{cat.Name}"); continue; }
            long beforeBytes = ctx.Bytes;
            long beforeFiles = ctx.Files;

            ctx.CatIndex = ++catIndex;
            ctx.CatName = cat.Name;
            Report(progress, ctx, null, true);

            if (cat.IsRecycleBin)
            {
                Report(progress, ctx, "回收站（C 盘）", true);
                var (size, _) = Native.QueryRecycleBin("C:\\");
                if (Native.EmptyRecycleBin("C:\\"))
                {
                    sum.RecycleEmptied = true;
                    sum.RecycleBytes = size;
                    ctx.Bytes += size;
                    Log.Info($"[清理] 回收站已清空，释放 {Fmt.Size(size)}");
                }
                else
                {
                    ctx.Errors.Add("回收站清空失败（可能被其他程序占用）");
                    Log.Warn("[清理] 回收站清空失败");
                }
            }
            else
            {
                foreach (var target in item.Resolved)
                {
                    ct.ThrowIfCancellationRequested();
                    // 第二道闸：排除名单里的路径绝不动手（扫描端已跳过，这里防数据文件/旧结果绕过）
                    if (ExcludeList.IsExcluded(target))
                    {
                        Log.Info("[清理] 排除名单命中，跳过：" + target);
                        continue;
                    }
                    DeleteTarget(target, cat, ctx, progress, ct);
                }
            }

            var catBytes = ctx.Bytes - beforeBytes;
            var catFiles = ctx.Files - beforeFiles;
            sum.Details.Add($"{cat.Name}：{Fmt.Size(catBytes)} / {catFiles} 个文件");
            Log.Info($"[清理] {cat.Name} 释放 {Fmt.Size(catBytes)}，删除 {catFiles} 个文件");
        }

        sum.DeletedBytes = ctx.Bytes;
        sum.DeletedFiles = ctx.Files;
        sum.SkippedFiles = ctx.Skipped;
        sum.SkippedBusy = ctx.SkippedBusy;
        sum.SkippedDenied = ctx.SkippedDenied;
        foreach (var e in ctx.Errors.Take(60)) sum.Errors.Add(e);

        Log.Info($"[清理] 合计释放 {Fmt.Size(sum.DeletedBytes)}，删除 {sum.DeletedFiles} 个文件，跳过 {sum.SkippedFiles} 个");
        return sum;
    }

    /// <summary>上报进度；force=true 时立刻上报（分类切换、目标切换等关键节点）。</summary>
    private static void Report(IProgress<CleanProgress> progress, Ctx ctx, string currentFile, bool force = false)
    {
        if (progress == null) return;
        ctx.SinceReport++;
        if (!force && ctx.SinceReport < 50) return;
        ctx.SinceReport = 0;
        progress.Report(new CleanProgress
        {
            Category = ctx.CatName,
            CurrentFile = currentFile ?? ctx.LastFile,
            CategoryIndex = ctx.CatIndex,
            CategoryCount = ctx.CatCount,
            DeletedBytes = ctx.Bytes,
            DeletedFiles = ctx.Files,
            SkippedFiles = ctx.Skipped
        });
    }

    private static void DeleteTarget(string target, JunkCategory cat, Ctx ctx,
        IProgress<CleanProgress> progress, CancellationToken ct)
    {
        bool isDir;
        try
        {
            var attr = File.GetAttributes(target);
            isDir = attr.HasFlag(FileAttributes.Directory);
            if (isDir && attr.HasFlag(FileAttributes.ReparsePoint)) return; // 不碰联结
        }
        catch { return; }

        if (!isDir)
        {
            if (PathGuard.IsAdminUndeletable(target)) return; // 内核/系统独占文件，不碰
            ctx.LastFile = target;
            Report(progress, ctx, target, true);
            DeleteOneFile(target, ctx, progress);
            return;
        }

        Report(progress, ctx, target, true);
        foreach (var file in PathUtil.SafeEnumerateFiles(target, ct).ToList())
        {
            ct.ThrowIfCancellationRequested();
            // 管理员也删不掉的系统独占日志：不算可清理、也不算失败，直接不碰
            if (PathGuard.IsAdminUndeletable(file)) continue;
            // 目录内部也有例外：用户可能只排除了某个子目录（如 %TEMP%\我的工程）
            if (ExcludeList.IsExcluded(file)) continue;
            ctx.LastFile = file;
            DeleteOneFile(file, ctx, progress);
            Report(progress, ctx, file);
        }

        if (cat.RemoveEmptyDirs) RemoveEmptySubDirs(target);
    }

    private static void DeleteOneFile(string file, Ctx ctx, IProgress<CleanProgress> progress = null)
    {
        long len = 0;
        try { len = new FileInfo(file).Length; } catch { }

        if (PathUtil.DeleteFileSafe(file, out var err))
        {
            ctx.Bytes += len;
            ctx.Files++;
        }
        else
        {
            ctx.Skipped++;
            if (err != null && err.StartsWith("权限不足", StringComparison.Ordinal)) ctx.SkippedDenied++;
            else if (err != null && err.StartsWith("文件被占用", StringComparison.Ordinal)) ctx.SkippedBusy++;
            if (ctx.Errors.Count < 200) ctx.Errors.Add($"{file} -> {err}");
        }
    }

    /// <summary>只删除目标目录内部的空子目录，绝不删目标目录本身。</summary>
    private static void RemoveEmptySubDirs(string root)
    {
        var dirs = new List<string>();
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var d = stack.Pop();
            if (!string.Equals(PathUtil.Norm(d), PathUtil.Norm(root), StringComparison.OrdinalIgnoreCase))
                dirs.Add(d);
            try { foreach (var sub in Directory.GetDirectories(d)) stack.Push(sub); } catch { }
        }

        foreach (var d in dirs.OrderByDescending(x => x.Length))
        {
            try
            {
                if (PathUtil.IsReparsePoint(d)) continue;
                if (Directory.Exists(d) && Directory.GetFileSystemEntries(d).Length == 0)
                    Directory.Delete(d, false);
            }
            catch { }
        }
    }
}
