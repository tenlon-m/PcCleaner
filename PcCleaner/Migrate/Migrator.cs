using System.Diagnostics;
using System.Security.Cryptography;
using PcCleaner.Core;

namespace PcCleaner.Migrate;

/// <summary>
/// 迁移执行器：复制 → 校验 → 建立联结 → 删除原目录。
/// 关键点：原位置保留 NTFS 目录联结，程序仍按 C:\... 访问，感知不到文件已经换盘。
/// </summary>
public sealed class Migrator
{
    private sealed class CopyCtx
    {
        public IProgress<MigrateProgress> Progress;
        public Stopwatch Watch = Stopwatch.StartNew();
        public long BytesDone;
        public long BytesTotal;
        public int FilesDone;
        public int FilesTotal;
        public string CurrentFile = string.Empty;
        public string Phase = "复制中";
        public DateTime LastReport = DateTime.MinValue;
        public readonly object Gate = new();
        /// <summary>校验阶段按文件数计进度（字节数此时早已等于总量，用字节算会一直 100%）。</summary>
        public int VerifyDone;
        public int VerifyTotal;

        public void Report(bool force = false)
        {
            lock (Gate)
            {
                var now = DateTime.UtcNow;
                if (!force && (now - LastReport).TotalMilliseconds < 120) return;
                LastReport = now;
                var elapsed = Watch.Elapsed.TotalSeconds;
                bool verifying = VerifyTotal > 0 && Phase != "复制中" && Phase != "准备中";

                Progress?.Report(new MigrateProgress
                {
                    Phase = Phase,
                    CurrentFile = CurrentFile,
                    BytesDone = BytesDone,
                    BytesTotal = BytesTotal,
                    Speed = verifying ? 0 : (elapsed > 0.2 ? BytesDone / elapsed : 0),
                    FilesDone = verifying ? VerifyDone : FilesDone,
                    FilesTotal = verifying ? VerifyTotal : FilesTotal,
                    PercentForce = verifying
                        ? (int)Math.Min(100, (long)VerifyDone * 100 / Math.Max(VerifyTotal, 1))
                        : -1
                });
            }
        }
    }

    public Task<MigrationRecord> MigrateAsync(MigrateItem item, MigrateOptions opt,
        IProgress<MigrateProgress> progress, CancellationToken ct)
        => Task.Run(() => MigrateCore(item, opt, progress, ct), ct);

    private MigrationRecord MigrateCore(MigrateItem item, MigrateOptions opt,
        IProgress<MigrateProgress> progress, CancellationToken ct)
    {
        var source = PathUtil.Norm(item.Path);
        if (!File.Exists(source) && !Directory.Exists(source))
            throw new InvalidOperationException("源路径不存在：" + source);

        var guard = PathGuard.CheckMigration(source, out var guardWhy);
        if (guard == GuardLevel.Block)
            throw new InvalidOperationException("该路径禁止迁移：" + (string.IsNullOrWhiteSpace(guardWhy) ? "系统保护目录" : guardWhy) + "\n" + source);

        // 第二道闸：用户自己加进排除名单的路径，界面不给勾、这里也再拦一次（防改数据文件绕过）
        if (ExcludeList.IsExcluded(source))
            throw new InvalidOperationException("该路径在你自己的排除名单里（永不清理 / 永不迁移）。要先迁移请到「设置 → 排除名单」里移除。\n" + source);

        if (item.IsFolder && PathUtil.IsReparsePoint(source))
            throw new InvalidOperationException("该目录已经是联结/符号链接，无需再次迁移");

        // 目录内部还有联结：复制会跳过它们，切换联结后原目录被删，这些入口就没了，程序会找不到运行时/共享目录
        if (item.IsFolder)
        {
            var links = PathUtil.CountLinks(source, ct);
            if (links > 0)
                throw new InvalidOperationException(
                    $"该目录内部还有 {links} 个目录联结/符号链接。迁移时这些链接不会被复制，切换后原目录被删除，" +
                    "依赖它们（运行时、共享技能目录、云盘挂载等）的程序会直接找不到文件，因此已拒绝迁移。\n" + source);
        }

        if (item.Kind == ItemKind.InstalledApp && !opt.AdvancedRegistry)
            throw new InvalidOperationException(
                "这是写入注册表的安装版软件。推荐做法：卸载后重新安装到目标盘。\n" +
                "如果确认要继续，请勾选【高级模式】后再迁移（会先备份注册表再替换安装路径，属于实验性功能）。");

        var targetRoot = PathUtil.Norm(opt.TargetRoot);
        if (string.IsNullOrWhiteSpace(targetRoot))
            throw new InvalidOperationException("请先选择迁移目标目录");
        if (!Directory.Exists(targetRoot)) Directory.CreateDirectory(targetRoot);

        var srcRootDrive = Path.GetPathRoot(source);
        var dstRootDrive = Path.GetPathRoot(targetRoot);
        if (string.Equals(srcRootDrive, dstRootDrive, StringComparison.OrdinalIgnoreCase) && !item.IsFolder)
            throw new InvalidOperationException("目标目录和源文件在同一个分区，迁移不会释放空间");
        if (string.Equals(srcRootDrive, dstRootDrive, StringComparison.OrdinalIgnoreCase) && item.IsFolder &&
            string.Equals(srcRootDrive, @"C:\", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("目标目录仍在 C 盘，迁移不会释放 C 盘空间，请选择 D/E 等其他分区");

        // 目标分区检查：必须是本地固定磁盘 + NTFS，否则联结会随设备拔除失效或丢失权限
        try
        {
            var drive = new DriveInfo(dstRootDrive);
            if (!drive.IsReady)
                throw new InvalidOperationException("目标分区未就绪（可能是刚插入的移动硬盘），请稍后再试");

            if (drive.DriveType != DriveType.Fixed)
                throw new InvalidOperationException(
                    $"目标分区是 {drive.DriveType}（可移动磁盘/网络盘），联结在设备拔出或断网后会失效。" +
                    "请选择本机的固定磁盘（如 D:、E:）作为迁移目标。");

            if (!string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"目标分区文件系统是 {drive.DriveFormat}，不是 NTFS。非 NTFS 分区无法保留文件权限/压缩等属性，" +
                    "部分软件迁移后可能因权限问题无法运行。请把目标改到 NTFS 分区。");

            if (drive.AvailableFreeSpace < item.Size + 200L * 1024 * 1024)
                throw new InvalidOperationException(
                    $"目标分区剩余空间不足：需要 {Fmt.Size(item.Size)}，当前可用 {Fmt.Size(drive.AvailableFreeSpace)}");
        }
        catch (ArgumentException) { }

        var name = item.Name;
        var targetPath = Path.Combine(targetRoot, name);
        if (File.Exists(targetPath) || Directory.Exists(targetPath))
            throw new InvalidOperationException("目标位置已存在同名文件/目录：" + targetPath);

        var record = new MigrationRecord
        {
            IsFolder = item.IsFolder,
            KindText = item.KindText,
            SourcePath = source,
            TargetPath = targetPath,
            Size = item.Size
        };

        var ctx = new CopyCtx
        {
            Progress = progress,
            BytesTotal = Math.Max(item.Size, 1),
            FilesTotal = item.IsFolder ? 1 : 1
        };

        Log.Info($"[迁移] 开始 {item.KindText}：{source} -> {targetPath}（{Fmt.Size(item.Size)}）");
        progress?.Report(new MigrateProgress { Phase = "准备中", BytesTotal = ctx.BytesTotal });

        try
        {
            if (item.IsFolder)
            {
                // 一次遍历拿到文件清单、空目录清单、联结数量；复制与校验都复用这份清单，避免重复遍历
                var stat = PathUtil.Measure(source, ct, true);
                if (stat.Links > 0)
                    throw new InvalidOperationException($"该目录内部还有 {stat.Links} 个目录联结，已拒绝迁移：" + source);

                var files = stat.FileList;
                ctx.FilesTotal = Math.Max(files.Count, 1);
                try
                {
                    CopyFolder(source, targetPath, stat, ctx, ct);
                    ctx.Phase = "校验中";
                    ctx.Report(true);
                    VerifyFolder(source, targetPath, stat, opt.StrictHash, ctx, ct);
                }
                catch
                {
                    // 复制/校验阶段失败（含取消）：清掉目标半成品，源目录一个字节都没动
                    CleanupPartialTarget(targetPath, true);
                    throw;
                }

                // 切换：改名 → 建联结 → 删备份（资料文件夹可选不留联结，直接删原目录）
                ctx.Phase = "切换到联结";
                ctx.Report(true);

                if (item.Kind == ItemKind.Data && !opt.CreateJunctionForData)
                {
                    ctx.Phase = "删除原目录";
                    ctx.Report(true);
                    long released0 = 0;
                    PathUtil.DeleteDirectoryTree(source, ct, ref released0, out var err0);
                    if (err0 != null) Log.Warn("[迁移] 删除原目录有残留：" + err0);
                    record.JunctionCreated = false;
                }
                else
                {
                    var backup = source + ".pc_moving_" + DateTime.Now.ToString("yyyyMMddHHmmss");

                    Directory.Move(source, backup);
                    if (!Junction.Create(source, targetPath))
                    {
                        try { Directory.Move(backup, source); } catch (Exception ex) { Log.Error("[迁移] 回退原目录失败", ex); }
                        throw new InvalidOperationException("创建目录联结失败，已保留原目录未改动。请确认目标盘为 NTFS 且有管理员权限。");
                    }

                    record.JunctionCreated = true;

                    // 验证联结可读
                    try
                    {
                        var probe = Directory.GetFileSystemEntries(source);
                        Log.Info($"[迁移] 联结验证通过，可见 {probe.Length} 个条目");
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("[迁移] 联结读取异常：" + ex.Message);
                    }

                    ctx.Phase = "清理原目录";
                    ctx.Report(true);
                    long released = 0;
                    PathUtil.DeleteDirectoryTree(backup, ct, ref released, out var delErr);
                    if (delErr != null) Log.Warn("[迁移] 清理原目录有残留：" + delErr);
                }

                // 高级模式：替换注册表里的旧安装路径
                if (item.Kind == ItemKind.InstalledApp && opt.AdvancedRegistry)
                {
                    try
                    {
                        var apps = InstalledAppIndex.Load();
                        var app = InstalledAppIndex.FindByPath(apps, source);
                        if (app != null)
                        {
                            record.RegBackupPath = RegistryPatcher.BackupKey(app.KeyPath);
                            var patch = RegistryPatcher.ReplacePathInKey(app.KeyPath, source, targetPath);
                            record.RegChanges = patch.Changes;
                            Log.Info($"[迁移] 注册表路径替换 {patch.Changes} 处，备份：{record.RegBackupPath}");
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Error("[迁移] 注册表替换失败（联结已建立，程序通常仍可运行）", ex);
                    }
                }
            }
            else
            {
                ctx.FilesTotal = 1;
                try
                {
                    CopySingleFile(source, targetPath, ctx, ct);
                    ctx.Phase = "校验中";
                    ctx.Report(true);
                    VerifyFile(source, targetPath, opt.StrictHash);
                }
                catch
                {
                    CleanupPartialTarget(targetPath, false);
                    throw;
                }

                ctx.Phase = "删除原文件";
                ctx.Report(true);
                var attr = File.GetAttributes(source);
                if (attr.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(source, attr & ~FileAttributes.ReadOnly);
                File.Delete(source);

                if (opt.CreateShortcut)
                {
                    var lnk = source + ".lnk";
                    if (ShortcutHelper.Create(lnk, targetPath))
                    {
                        record.ShortcutPath = lnk;
                        Log.Info("[迁移] 已在原位置创建快捷方式：" + lnk);
                    }
                }
            }

            record.Status = "Active";
            new MigrationStoreAccessor().Store.Add(record);
            Log.Info($"[迁移] 完成：{source} -> {targetPath}");
            ctx.Phase = "完成";
            ctx.Report(true);
            return record;
        }
        catch (OperationCanceledException)
        {
            record.Status = "Cancelled";
            record.Error = "用户取消";
            Log.Warn("[迁移] 用户取消：" + source);
            throw;
        }
        catch (Exception ex)
        {
            record.Status = "Failed";
            record.Error = ex.Message;
            Log.Error("[迁移] 失败：" + source, ex);
            throw;
        }
    }

    // 方便未来替换存储实现
    private sealed class MigrationStoreAccessor
    {
        public MigrationStore Store { get; } = MigrationStore.Load();
    }

    /// <summary>清理复制/校验阶段失败留下的半成品（只在尚未切换联结时调用，不会碰到源数据）。</summary>
    private static void CleanupPartialTarget(string targetPath, bool isFolder)
    {
        try
        {
            if (isFolder)
            {
                if (!Directory.Exists(targetPath)) return;
                if (PathUtil.IsReparsePoint(targetPath)) return;  // 绝不跟进联结
                long released = 0;
                PathUtil.DeleteDirectoryTree(targetPath, CancellationToken.None, ref released, out _);
                Log.Info($"[迁移] 已清理目标半成品：{targetPath}");
            }
            else
            {
                if (!File.Exists(targetPath)) return;
                var attr = File.GetAttributes(targetPath);
                if (attr.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(targetPath, attr & ~FileAttributes.ReadOnly);
                File.Delete(targetPath);
                Log.Info($"[迁移] 已清理目标半成品：{targetPath}");
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"[迁移] 清理目标半成品失败（可手动删除）：{targetPath} -> {ex.Message}");
        }
    }

    /// <summary>
    /// 复制目录：先按清单把整棵目录结构建出来（含空目录），再逐个复制文件并保留时间与属性。
    /// 空目录必须建出来，否则像项目模板、占位目录这种依赖目录结构存在的程序会遇到"目录不存在"。
    /// </summary>
    private static void CopyFolder(string source, string target, PathUtil.TreeStat stat, CopyCtx ctx, CancellationToken ct)
    {
        Directory.CreateDirectory(target);

        // 1) 目录结构（含空目录）
        var dirAttrs = new List<(string Src, string Dst)>();
        foreach (var dir in stat.Dirs)
        {
            ct.ThrowIfCancellationRequested();
            string rel;
            try { rel = Path.GetRelativePath(source, dir); } catch { continue; }
            var dest = Path.Combine(target, rel);
            try
            {
                Directory.CreateDirectory(dest);
                dirAttrs.Add((dir, dest));
            }
            catch (Exception ex) { Log.Warn($"[迁移] 建目录失败 {dest}：{ex.Message}"); }
        }

        // 2) 文件
        foreach (var file in stat.FileList)
        {
            ct.ThrowIfCancellationRequested();
            string rel;
            try { rel = Path.GetRelativePath(source, file); } catch { continue; }
            var dest = Path.Combine(target, rel);
            try
            {
                var destDir = Path.GetDirectoryName(dest);
                if (!string.IsNullOrEmpty(destDir)) Directory.CreateDirectory(destDir);
                CopyStream(file, dest, ctx, ct);
                try { File.SetLastWriteTime(dest, File.GetLastWriteTime(file)); } catch { }
                PreserveFileAttributes(file, dest);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Log.Warn($"[迁移] 复制失败 {file} -> {dest}：{ex.Message}");
                throw new IOException($"复制失败：{Path.GetFileName(file)}（{ex.Message}）", ex);
            }
        }

        // 3) 目录属性与时间（自底向上，先子后父，避免父目录时间被后续写入改掉）
        for (int i = dirAttrs.Count - 1; i >= 0; i--)
        {
            var (srcDir, dstDir) = dirAttrs[i];
            try
            {
                var a = File.GetAttributes(srcDir);
                var keep = a & (FileAttributes.Hidden | FileAttributes.System);
                if (keep != 0) File.SetAttributes(dstDir, keep);
            }
            catch { }
            try { Directory.SetLastWriteTime(dstDir, Directory.GetLastWriteTime(srcDir)); } catch { }
        }
        try { Directory.SetLastWriteTime(target, Directory.GetLastWriteTime(source)); } catch { }

        ctx.Report(true);
    }

    /// <summary>保留隐藏/系统/只读/存档这类属性（内容复制不带属性，缺少后个别程序会认不出配置文件）。</summary>
    private static void PreserveFileAttributes(string src, string dst)
    {
        try
        {
            var a = File.GetAttributes(src);
            var keep = a & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReadOnly | FileAttributes.Archive);
            if (keep != 0) File.SetAttributes(dst, keep);
        }
        catch { }
    }

    private static void CopySingleFile(string source, string target, CopyCtx ctx, CancellationToken ct)
    {
        CopyStream(source, target, ctx, ct);
        try { File.SetLastWriteTime(target, File.GetLastWriteTime(source)); } catch { }
        ctx.Report(true);
    }

    private static void CopyStream(string source, string target, CopyCtx ctx, CancellationToken ct)
    {
        ctx.CurrentFile = source;
        ctx.Report();
        using var src = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20);
        using var dst = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        var buffer = new byte[1 << 20];
        int read;
        while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            dst.Write(buffer, 0, read);
            ctx.BytesDone += read;
            ctx.Report();
        }
        ctx.FilesDone++;
        ctx.Report();
    }

    private static void VerifyFolder(string source, string target, PathUtil.TreeStat stat, bool strictHash, CopyCtx ctx, CancellationToken ct)
    {
        // 目录结构（含空目录）也必须一致
        foreach (var dir in stat.Dirs)
        {
            ct.ThrowIfCancellationRequested();
            string rel;
            try { rel = Path.GetRelativePath(source, dir); } catch { continue; }
            if (!Directory.Exists(Path.Combine(target, rel)))
                throw new IOException("校验失败：目标缺少目录 " + rel);
        }

        int total = Math.Max(stat.FileList.Count, 1);
        int done = 0;
        string firstError = null;
        var gate = new object();

        ctx.Phase = strictHash ? "MD5 校验" : "校验中";
        ctx.VerifyDone = 0;
        ctx.VerifyTotal = Math.Max(stat.FileList.Count, 1);
        ctx.Report(true);

        // 大小校验很快，MD5 要读两遍盘，所以并行做（4 路）；进度按文件数推进，
        // 否则大目录校验时进度条一直停在 100%，看着像卡死。
        var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct };
        Parallel.ForEach(stat.FileList, options, (file, state) =>
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var rel = Path.GetRelativePath(source, file);
                var dest = Path.Combine(target, rel);
                if (!File.Exists(dest))
                    throw new IOException("校验失败：目标缺少文件 " + rel);

                var a = new FileInfo(file).Length;
                var b = new FileInfo(dest).Length;
                if (a != b)
                    throw new IOException($"校验失败：{rel} 大小不一致（{a} / {b}）");

                if (strictHash)
                {
                    var ha = HashFile(file);
                    var hb = HashFile(dest);
                    if (!string.Equals(ha, hb, StringComparison.OrdinalIgnoreCase))
                        throw new IOException($"校验失败：{rel} MD5 不一致");
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                lock (gate)
                {
                    firstError ??= ex.Message;
                }
                state.Stop();
            }

            int d = Interlocked.Increment(ref done);
            ctx.VerifyDone = d;
            ctx.Report(d == total);
        });

        if (firstError != null) throw new IOException(firstError);

        ctx.VerifyTotal = 0;   // 校验结束，后面的阶段按字节/常规计数显示
        Log.Info($"[迁移] 校验通过（{(strictHash ? "MD5" : "大小+数量")}），共 {stat.FileList.Count} 个文件、{stat.Dirs.Count} 个目录");
    }

    private static void VerifyFile(string source, string target, bool strictHash)
    {
        var a = new FileInfo(source);
        var b = new FileInfo(target);
        if (a.Length != b.Length) throw new IOException("校验失败：文件大小不一致");
        if (strictHash && !string.Equals(HashFile(source), HashFile(target), StringComparison.OrdinalIgnoreCase))
            throw new IOException("校验失败：MD5 不一致");
    }

    private static string HashFile(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20);
        return Convert.ToHexString(MD5.HashData(fs));
    }

    // ---------------- 回滚 ----------------
    public Task RollbackAsync(MigrationRecord record, IProgress<string> status, CancellationToken ct)
        => Task.Run(() => RollbackCore(record, status, ct), ct);

    private void RollbackCore(MigrationRecord record, IProgress<string> status, CancellationToken ct)
    {
        if (record.Status != "Active")
            throw new InvalidOperationException("该记录状态为 " + record.Status + "，无需回滚");

        var source = record.SourcePath;
        var target = record.TargetPath;

        status?.Report("检查现场…");

        if (record.IsFolder)
        {
            if (Directory.Exists(source) && PathUtil.IsReparsePoint(source))
            {
                status?.Report("删除目录联结…");
                if (!Junction.Delete(source))
                    throw new InvalidOperationException("删除联结失败，可能有程序正在占用该目录");
            }
            else if (Directory.Exists(source) && Directory.GetFileSystemEntries(source).Length > 0)
            {
                throw new InvalidOperationException("原位置已经存在真实目录且非空，为避免覆盖数据已中止回滚：" + source);
            }
            else if (Directory.Exists(source))
            {
                Directory.Delete(source, false);
            }

            if (!Directory.Exists(target))
                throw new InvalidOperationException("迁移目标已不存在，无法回滚：" + target);

            status?.Report("把数据搬回 C 盘…");
            MoveDirectory(target, source, ct);
        }
        else
        {
            if (!File.Exists(target))
                throw new InvalidOperationException("迁移目标已不存在，无法回滚：" + target);
            if (File.Exists(source))
                throw new InvalidOperationException("原位置已有同名文件，已中止回滚：" + source);
            MoveFile(target, source);
        }

        if (!string.IsNullOrEmpty(record.ShortcutPath) && File.Exists(record.ShortcutPath))
        {
            try { File.Delete(record.ShortcutPath); } catch { }
        }

        if (!string.IsNullOrEmpty(record.RegBackupPath) && File.Exists(record.RegBackupPath))
        {
            status?.Report("恢复注册表备份…");
            RegistryPatcher.Restore(record.RegBackupPath);
        }

        record.Status = "RolledBack";
        MigrationStore.MarkStatus(record.Id, "RolledBack");
        Log.Info("[回滚] 完成：" + source);
        status?.Report("回滚完成");
    }

    private static void MoveDirectory(string source, string dest, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(dest) ?? dest);
            Directory.Move(source, dest);
            return;
        }
        catch (IOException) { /* 跨分区，改为复制+删除 */ }

        var stat = PathUtil.Measure(source, ct, true);
        var ctx = new CopyCtx { Progress = null, BytesTotal = Math.Max(1, stat.Size), FilesTotal = Math.Max(stat.FileCount, 1) };
        CopyFolder(source, dest, stat, ctx, ct);
        long released = 0;
        PathUtil.DeleteDirectoryTree(source, ct, ref released, out var err);
        if (err != null) Log.Warn("[回滚] 删除原目标残留：" + err);
    }

    private static void MoveFile(string source, string dest)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dest) ?? dest);
        try { File.Move(source, dest); }
        catch (IOException)
        {
            File.Copy(source, dest, false);
            File.Delete(source);
        }
    }
}
