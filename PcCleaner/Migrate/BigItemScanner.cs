using PcCleaner.Core;

namespace PcCleaner.Migrate;

/// <summary>
/// 扫描 C 盘常用目录：按大小排序，识别 绿色软件 / 安装版软件 / 资料文件夹 / 大文件。
/// 只扫一层子项（大文件夹不再往里展开），避免全盘遍历过慢。
/// </summary>
public sealed class BigItemScanner
{
    public static List<string> DefaultRoots()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = new List<string> { profile };

        // 用户目录下的这几个文件夹只扫它们的子项，便于找到真正占空间的大文件
        foreach (var sub in new[] { "Downloads", "Documents", "Videos" })
        {
            var p = Path.Combine(profile, sub);
            if (Directory.Exists(p)) roots.Add(p);
        }

        foreach (var env in new[] { "ProgramFiles", "ProgramFiles(x86)", "ProgramData" })
        {
            var p = Environment.GetEnvironmentVariable(env);
            if (!string.IsNullOrWhiteSpace(p) && Directory.Exists(p)) roots.Add(p);
        }
        return roots.Where(r => !string.IsNullOrWhiteSpace(r) && Directory.Exists(r)).Distinct().ToList();
    }

    public async Task<List<MigrateItem>> ScanAsync(IEnumerable<string> roots, long thresholdBytes,
        IProgress<string> status, CancellationToken ct)
    {
        var rootList = roots.Where(Directory.Exists).ToList();
        status?.Report("读取已安装软件列表…");
        var apps = await Task.Run(InstalledAppIndex.Load, ct);

        var items = new List<MigrateItem>();
        // 并发 2 个目录：全盘遍历按顺序走，别把磁盘队列占满（否则其他模块和系统都会卡）
        var gate = new SemaphoreSlim(2);
        var tasks = new List<Task>();

        foreach (var root in rootList)
        {
            status?.Report($"正在扫描 {root} …");
            List<string> dirs, files;
            try
            {
                dirs = Directory.GetDirectories(root).ToList();
                files = Directory.GetFiles(root).ToList();
            }
            catch (Exception ex)
            {
                Log.Warn($"扫描 {root} 失败：{ex.Message}");
                continue;
            }

            foreach (var dir in dirs)
            {
                // 结构性禁止的目录（Windows / AppData / 分区根…）直接跳过，不进列表；
                // 系统组件与含联结的目录仍然列出来，标成"受保护"，看得见但勾不了。
                if (PathGuard.IsStructuralBlock(dir)) continue;
                // 用户排除名单：连列都不列（列表越干净，越不容易误勾）
                if (ExcludeList.IsExcluded(dir)) continue;

                ct.ThrowIfCancellationRequested();
                await gate.WaitAsync(ct);
                tasks.Add(Task.Run(() =>
                {
                    try
                    {
                        try { Thread.CurrentThread.Priority = ThreadPriority.BelowNormal; } catch { }
                        var item = BuildFolderItem(dir, apps, thresholdBytes, ct);
                        if (item != null) lock (items) items.Add(item);
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { Log.Warn($"统计 {dir} 失败：{ex.Message}"); }
                    finally { gate.Release(); }
                }, ct));
            }

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                if (ExcludeList.IsExcluded(file)) continue;
                try
                {
                    var fi = new FileInfo(file);
                    if (!fi.Exists || fi.Length < thresholdBytes) continue;
                    items.Add(new MigrateItem
                    {
                        Path = fi.FullName,
                        IsFolder = false,
                        Size = fi.Length,
                        LastWriteTime = fi.LastWriteTime,
                        Kind = ItemKind.File,
                        Reason = "普通文件",
                        Guard = PathGuard.CheckMigration(fi.FullName)
                    });
                }
                catch { }
            }
        }

        await Task.WhenAll(tasks);

        // C 盘根目录的大文件（如 hiberfil.sys 之类的系统文件会被保护规则跳过）
        try
        {
            status?.Report("扫描 C 盘根目录大文件…");
            foreach (var file in Directory.GetFiles(@"C:\"))
            {
                var fi = new FileInfo(file);
                if (!fi.Exists || fi.Length < thresholdBytes) continue;
                if (ExcludeList.IsExcluded(fi.FullName)) continue;
                var guard = PathGuard.CheckMigration(fi.FullName);
                try
                {
                    var attr = fi.Attributes;
                    if (attr.HasFlag(FileAttributes.System)) continue;
                }
                catch { continue; }
                items.Add(new MigrateItem
                {
                    Path = fi.FullName,
                    IsFolder = false,
                    Size = fi.Length,
                    LastWriteTime = fi.LastWriteTime,
                    Kind = ItemKind.File,
                    Reason = "C 盘根目录文件",
                    Guard = guard
                });
            }
        }
        catch { }

        status?.Report("整理扫描结果…");

        return items
            .GroupBy(i => i.Path, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderByDescending(i => i.Size)
            .ToList();
    }

    private static MigrateItem BuildFolderItem(string dir, List<InstalledApp> apps, long thresholdBytes, CancellationToken ct)
    {
        if (PathUtil.IsReparsePoint(dir)) return null;

        // 一次遍历同时拿到大小、嵌套联结数量、子目录列表（联结不跟进）
        var stat = PathUtil.Measure(dir, ct);
        if (stat.Size < thresholdBytes) return null;

        var guard = PathGuard.CheckMigration(dir, out var guardWhy);

        // 目录内部还有联结/符号链接：迁移复制时会跳过它们，切换联结后原目录被删，
        // 这些入口就彻底消失了（例如 runtime\current、node_modules 链接、技能目录链接），程序直接起不来。
        if (stat.Links > 0)
        {
            if (guard == GuardLevel.Block)
                guardWhy = $"{guardWhy}；另含 {stat.Links} 个嵌套联结";
            else
            {
                guard = GuardLevel.Block;
                guardWhy = $"目录内含 {stat.Links} 个目录联结/符号链接（程序靠它们指向运行时或共享目录），" +
                           "迁移会丢掉这些入口导致程序无法启动，已禁止迁移";
            }
        }

        var item = new MigrateItem
        {
            Path = dir,
            IsFolder = true,
            Size = stat.Size,
            LastWriteTime = SafeLastWrite(dir),
            Guard = guard
        };

        var app = InstalledAppIndex.FindByPath(apps, dir);
        string kindReason;
        if (app != null && !string.IsNullOrEmpty(app.InstallLocation) &&
            PathUtil.IsUnder(dir, app.InstallLocation))
        {
            item.Kind = ItemKind.InstalledApp;
            item.AppName = app.Name;
            kindReason = $"注册表已注册：{app.Name}";
        }
        else
        {
            var exe = FindTopExecutable(dir);
            if (exe != null)
            {
                item.Kind = ItemKind.GreenApp;
                kindReason = $"目录内有可执行文件：{Path.GetFileName(exe)}（无注册表记录）";
            }
            else
            {
                item.Kind = ItemKind.Data;
                kindReason = "未发现可执行文件，按资料文件夹处理";
            }
        }

        // 受保护的条目直接把“为什么不能迁”写在识别依据里，不再显示类型依据（避免误导）
        item.Reason = guard == GuardLevel.Block
            ? (string.IsNullOrWhiteSpace(guardWhy) ? "受保护目录" : guardWhy)
            : (string.IsNullOrWhiteSpace(guardWhy) ? kindReason : kindReason + "；" + guardWhy);

        return item;
    }

    private static DateTime SafeLastWrite(string dir)
    {
        try { return Directory.GetLastWriteTime(dir); } catch { return DateTime.MinValue; }
    }

    /// <summary>在目录（含一层子目录）里找主 exe。</summary>
    private static string FindTopExecutable(string dir)
    {
        try
        {
            var top = Directory.GetFiles(dir, "*.exe");
            if (top.Length > 0) return top.OrderByDescending(f => new FileInfo(f).Length).First();

            foreach (var sub in Directory.GetDirectories(dir))
            {
                try
                {
                    var exes = Directory.GetFiles(sub, "*.exe");
                    if (exes.Length > 0) return exes.OrderByDescending(f => new FileInfo(f).Length).First();
                }
                catch { }
            }
        }
        catch { }
        return null;
    }
}
