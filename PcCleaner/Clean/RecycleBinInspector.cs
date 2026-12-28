using System.Text;
using PcCleaner.Core;

namespace PcCleaner.Clean;

/// <summary>回收站里的一个顶层条目（回收站列表里看到的那一项）。</summary>
public sealed class RecycleEntry
{
    public string Name { get; init; } = "";            // 原文件名 / 文件夹名
    public string OriginalPath { get; init; } = "";     // 删除前的完整路径（从 $I 元数据里读）
    public bool IsFolder { get; init; }
    public long Bytes { get; set; }                     // 文件=元数据里的大小；文件夹=实测（MeasureFolders 补）
    public DateTime? DeletedAt { get; init; }
    public string Sid { get; init; } = "";              // 属于哪个用户的回收站
    public string RPath { get; init; } = "";            // 磁盘上的真实位置（$R 开头）
}

/// <summary>一个磁盘上的回收站盘点结果。</summary>
public sealed class RecycleDriveInfo
{
    public string Root { get; init; } = "";        // "C:\"
    public string DriveName { get; init; } = "";   // "C:"
    public int Folders { get; set; }
    public int Files { get; set; }
    public long Bytes { get; set; }
    public long QueryCount { get; set; }           // SHQueryRecycleBin 的系统口径
    public long QuerySize { get; set; }
    public List<RecycleEntry> Entries { get; } = new();
    public List<string> Problems { get; } = new();
    public bool BinsFound { get; set; }               // 是否真的存在 $Recycle.Bin
    public int ItemCount => Folders + Files;
    public long FolderBytes { get; set; }             // 文件夹条目实测占用（$I 里通常不写，靠 MeasureFolders 补）
    public string Status { get; set; } = "";          // 清空后的结果文案

    public string SizeText => Bytes > 0 ? Fmt.Size(Bytes) : (QuerySize > 0 ? Fmt.Size(QuerySize) : "0 B");
}

/// <summary>扫描 / 清空进度。</summary>
public sealed class RecycleProgress
{
    public string Stage { get; init; } = "";
    public int Percent { get; init; }
    public string Message { get; init; } = "";
}

/// <summary>
/// 回收站盘点：把每个本地磁盘 $Recycle.Bin 下的条目（文件 / 文件夹、原始路径、大小、删除时间）读出来，
/// 供界面显示"到底要清掉什么"，而不是只给一个项数和总大小。
/// 数据来源：$I 元数据文件（$I 开头 8+8+8 字节后是原路径），$R 是真实数据。
/// </summary>
public static class RecycleBinInspector
{
    /// <summary>要盘点的磁盘：就绪的本地固定磁盘（不含光驱、U 盘、网络盘）。</summary>
    public static List<(string Root, string Name)> FixedDrives()
    {
        var list = new List<(string, string)>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady || d.DriveType != DriveType.Fixed) continue;
                    if (d.Name.Length < 2) continue;
                    list.Add((d.RootDirectory.FullName, d.Name.TrimEnd('\\')));
                }
                catch { }
            }
        }
        catch (Exception ex) { Log.Warn("枚举磁盘失败：" + ex.Message); }
        return list.OrderBy(x => x.Item1, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>盘点所有本地磁盘的回收站。回调会实时报进度。</summary>
    public static List<RecycleDriveInfo> Scan(IProgress<RecycleProgress> progress = null, CancellationToken ct = default)
    {
        var drives = FixedDrives();
        var result = new List<RecycleDriveInfo>();
        for (int i = 0; i < drives.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (root, name) = drives[i];
            int basePercent = drives.Count == 0 ? 0 : i * 100 / drives.Count;
            progress?.Report(new RecycleProgress
            {
                Stage = "扫描",
                Percent = basePercent,
                Message = $"正在读取 {name} 的回收站（第 {i + 1}/{drives.Count} 个磁盘）…"
            });

            var info = ScanOne(root, name, (frac, msg) =>
            {
                int p = basePercent + (drives.Count == 0 ? 0 : (int)(frac * 100.0 / drives.Count));
                progress?.Report(new RecycleProgress { Stage = "扫描", Percent = Math.Min(99, p), Message = msg });
            }, ct);
            result.Add(info);
        }

        progress?.Report(new RecycleProgress
        {
            Stage = "扫描",
            Percent = 100,
            Message = "扫描完成：" + string.Join("；", result.Where(r => r.ItemCount > 0)
                .Select(r => $"{r.DriveName} 文件夹 {r.Folders} 个、文件 {r.Files} 个、{r.SizeText}"))
        });
        return result;
    }

    private static RecycleDriveInfo ScanOne(string root, string name, Action<double, string> report, CancellationToken ct)
    {
        var info = new RecycleDriveInfo { Root = root, DriveName = name };
        var (qSize, qCount) = Native.QueryRecycleBin(root);
        info.QuerySize = qSize;
        info.QueryCount = qCount;

        var binRoot = Path.Combine(root, "$Recycle.Bin");
        if (!Directory.Exists(binRoot))
        {
            // 没有 $Recycle.Bin 目录：要么从来没删过东西，要么系统口径说有项但目录读不到
            if (qCount > 0) info.Problems.Add("读不到 $Recycle.Bin 目录（权限不足或磁盘为只读）");
            report(1.0, $"{name} 没有回收站目录");
            return info;
        }

        info.BinsFound = true;
        string[] sids;
        try { sids = Directory.GetDirectories(binRoot); }
        catch (Exception ex)
        {
            info.Problems.Add("读取 $Recycle.Bin 失败：" + ex.Message);
            report(1.0, $"{name} 回收站读取失败");
            return info;
        }

        // 关键：以 $R（真实数据）为准枚举条目，$I 只用来取原名/原路径/删除时间。
        // 目录里常有"只剩 $I 没有 $R"的陈旧元数据（本机 D 盘就有 224 个），
        // 按 $I 数会虚增项数、把已经不存在的条目算进来，还会把文件夹误判成文件。
        var jobs = new List<(string Sid, string RPath, string IPath)>();
        var staleMeta = 0;
        foreach (var sidDir in sids)
        {
            ct.ThrowIfCancellationRequested();
            var sid = Path.GetFileName(sidDir);
            string[] entries;
            try { entries = Directory.GetFileSystemEntries(sidDir); }
            catch (Exception ex)
            {
                info.Problems.Add($"用户 {ShortSid(sid)} 的回收站读不到：{ex.Message}（以管理员身份运行可读取全部用户）");
                continue;
            }

            var metas = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in entries)
            {
                var fn = Path.GetFileName(e);
                if (fn.Length > 2 && fn.StartsWith("$I", StringComparison.OrdinalIgnoreCase))
                    metas[fn[2..]] = e;
            }
            foreach (var e in entries)
            {
                var fn = Path.GetFileName(e);
                if (fn.Length <= 2 || !fn.StartsWith("$R", StringComparison.OrdinalIgnoreCase)) continue;
                var suffix = fn[2..];
                metas.TryGetValue(suffix, out var iPath);
                jobs.Add((sid, e, iPath ?? ""));
            }
            staleMeta += metas.Count - jobs.Count(j => j.Sid == sid && j.IPath.Length > 0);
        }
        if (staleMeta > 0)
            info.Problems.Add($"另有 {staleMeta} 条只剩元数据（$I）没有实际文件（$R）的陈旧记录，不计入项数");

        if (jobs.Count == 0)
        {
            info.Bytes = qSize;
            report(1.0, $"{name} 回收站没有可列出的条目");
            return info;
        }

        int done = 0;
        foreach (var (sid, rPath, iPath) in jobs)
        {
            ct.ThrowIfCancellationRequested();
            done++;
            if ((done & 0x1F) == 0)
                report((double)done / jobs.Count * 0.98,
                    $"{name}：正在统计 {done}/{jobs.Count} 项…");

            bool isDir = false;
            long bytes = 0;
            try
            {
                var attr = File.GetAttributes(rPath);
                isDir = (attr & FileAttributes.Directory) != 0;
            }
            catch
            {
                try { isDir = Directory.Exists(rPath); } catch { isDir = false; }
            }

            Meta meta = default;
            if (iPath.Length > 0)
            {
                try { meta = ParseMeta(iPath); }
                catch (Exception ex) { info.Problems.Add("解析 " + Path.GetFileName(iPath) + " 失败：" + ex.Message); }
            }
            bytes = meta.Size;

            var entry = new RecycleEntry
            {
                Name = meta.Name.Length > 0 ? meta.Name
                     : ("$R 条目 " + Path.GetFileName(rPath)[2..]),
                OriginalPath = meta.OriginalPath,
                IsFolder = isDir,
                Bytes = bytes,
                DeletedAt = meta.DeletedAt,
                Sid = sid,
                RPath = rPath
            };
            if (isDir) info.Folders++; else info.Files++;
            info.Bytes += bytes;
            info.Entries.Add(entry);
        }

        // 文件夹大小如果元数据里是 0（部分系统版本不写），按系统口径补足总量，避免显示 0 B
        if (info.Bytes <= 0 && qSize > 0) info.Bytes = qSize;
        if (qCount > info.ItemCount)
            info.Problems.Add($"系统口径 {qCount} 项，另有 {qCount - info.ItemCount} 项读不到明细（属于其他用户的回收站，以管理员身份运行可读）");
        report(1.0, $"{name} 回收站 {info.ItemCount} 项 / {info.SizeText}（文件夹 {info.Folders}、文件 {info.Files}）");
        Log.Info($"[回收站] {name} 盘点：文件夹 {info.Folders} 个、文件 {info.Files} 个、{info.SizeText}（系统口径 {qCount} 项 / {Fmt.Size(qSize)}）");
        return info;
    }

    private readonly record struct Meta(string Name, string OriginalPath, long Size, DateTime? DeletedAt);

    /// <summary>解析 $I 元数据：版本(8) 大小(8) 删除时间(8) [名字长度(4)] 原路径(UTF-16)。</summary>
    private static Meta ParseMeta(string iPath)
    {
        using var fs = new FileStream(iPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.SequentialScan);
        var buf = new byte[Math.Min(fs.Length, 64 * 1024)];
        int read = fs.Read(buf, 0, buf.Length);
        if (read < 24) return new Meta("", "", 0, null);

        long version = BitConverter.ToInt64(buf, 0);
        long size = BitConverter.ToInt64(buf, 8);
        long ft = BitConverter.ToInt64(buf, 16);
        DateTime? deleted = null;
        try
        {
            if (ft > 0) deleted = DateTime.FromFileTimeUtc(ft).ToLocalTime();
        }
        catch { }

        int pathOffset;
        int charCount;
        if (version >= 2)
        {
            if (read < 28) return new Meta("", "", size, deleted);
            charCount = BitConverter.ToInt32(buf, 24);
            pathOffset = 28;
        }
        else
        {
            charCount = 0;      // 版本 1：直接是 null 结尾的 UTF-16 路径
            pathOffset = 24;
        }

        int avail = read - pathOffset;
        if (avail <= 0) return new Meta("", "", size, deleted);
        if (charCount <= 0 || charCount * 2 > avail) charCount = avail / 2;
        var path = Encoding.Unicode.GetString(buf, pathOffset, Math.Min(charCount * 2, avail))
            .TrimEnd('\0');
        if (path.Length == 0) return new Meta("", "", size, deleted);

        string name;
        try { name = Path.GetFileName(path.TrimEnd('\\')); }
        catch { name = path; }
        if (string.IsNullOrEmpty(name)) name = path;
        return new Meta(name, path, size, deleted);
    }

    private static string ShortSid(string sid)
    {
        if (string.IsNullOrEmpty(sid)) return "?";
        if (sid == "S-1-5-18") return "SYSTEM";
        var idx = sid.LastIndexOf('-');
        return idx > 0 ? "…" + sid[(idx + 1)..] : sid;
    }

    /// <summary>
    /// 补充统计"文件夹条目"的实际占用：$I 元数据对文件夹通常不写大小（本机实测要么 0 要么是垃圾值），
    /// 只能顺着 $R 目录挨个文件加。这一步放在首屏之后做，扫描秒开、大小随后填上。
    /// </summary>
    public static void MeasureFolders(RecycleDriveInfo drive, Action<int, int> progress, CancellationToken ct)
    {
        var folders = drive.Entries.Where(e => e.IsFolder).ToList();
        int done = 0;
        long sum = 0;
        foreach (var e in folders)
        {
            ct.ThrowIfCancellationRequested();
            done++;
            long bytes = 0;
            try
            {
                foreach (var f in Directory.EnumerateFiles(e.RPath, "*", new EnumerationOptions
                         {
                             RecurseSubdirectories = true,
                             IgnoreInaccessible = true,
                             AttributesToSkip = 0,
                             ReturnSpecialDirectories = false
                         }))
                {
                    try { bytes += new FileInfo(f).Length; } catch { }
                    if ((done & 0x1F) == 0) ct.ThrowIfCancellationRequested();
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }
            e.Bytes = bytes;
            sum += bytes;
            progress?.Invoke(done, folders.Count);
        }
        drive.FolderBytes = sum;
        Log.Info($"[回收站] {drive.DriveName} 文件夹实际占用合计 {Fmt.Size(sum)}（{folders.Count} 个文件夹）");
    }

    /// <summary>清空一个磁盘的回收站，返回是否调用成功（真正的结果要再查一次）。</summary>
    public static bool EmptyOne(RecycleDriveInfo drive)
    {
        var ok = Native.EmptyRecycleBin(drive.Root);
        var (leftSize, leftCount) = Native.QueryRecycleBin(drive.Root);
        int before = drive.ItemCount > 0 ? drive.ItemCount : (int)Math.Min(int.MaxValue, drive.QueryCount);
        long beforeBytes = drive.Bytes > 0 ? drive.Bytes : drive.QuerySize;
        drive.Status = StatusText(before, leftCount, leftSize, ok, beforeBytes);

        Log.Info($"[回收站] {drive.DriveName} 清空前 {before} 项 / {Fmt.Size(beforeBytes)}，清空后剩 {leftCount} 项 / {Fmt.Size(leftSize)}；{drive.Status}");
        return ok;
    }

    /// <summary>清空结果的文案（抽出来便于回归测试：不碰真实回收站也能验这段判断）。</summary>
    public static string StatusText(int before, long leftCount, long leftSize, bool apiOk, long beforeBytes)
    {
        if (!apiOk && leftCount >= before)
            return $"清空失败：{before} 项仍在（可能被占用或权限不足）";
        if (leftCount > 0)
            return $"部分清空：原 {before} 项，仍剩 {leftCount} 项（{Fmt.Size(leftSize)}）";
        return $"已清空 {before} 项，释放 {Fmt.Size(beforeBytes)}";
    }
}
