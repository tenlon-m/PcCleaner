using Microsoft.Win32;
using PcCleaner.Core;

namespace PcCleaner.Clean;

public enum ResidueKind
{
    /// <summary>注册表里登记了，但安装目录 / 卸载程序已经不存在。</summary>
    BrokenEntry,
    /// <summary>软件目录里的空文件夹残留。</summary>
    EmptyFolder,
    /// <summary>内部只剩空子目录、一个文件都没有的目录树（多层残留）。</summary>
    EmptyTree,
    /// <summary>启动文件夹里的快捷方式，指向的程序已经不存在（卸载遗留）。</summary>
    BrokenStartup
}

public sealed class ResidueItem
{
    public string Name { get; set; } = string.Empty;
    public string Publisher { get; set; } = string.Empty;
    public ResidueKind Kind { get; set; }
    public string HiveName { get; set; } = string.Empty;   // HKLM / HKCU
    public string RegistryPath { get; set; } = string.Empty; // Software\Microsoft\...\Uninstall\xxx
    public string View { get; set; } = "64";                // 64 / 32
    public string TargetPath { get; set; } = string.Empty;  // 失效的安装路径或空目录
    public string Detail { get; set; } = string.Empty;
    /// <summary>是否位于系统盘以外的磁盘（默认不勾选，避免动到用户自己放在 D/E 盘的数据）。</summary>
    public bool OnOtherDrive { get; set; }

    public string KindText => Kind switch
    {
        ResidueKind.BrokenEntry => "注册表残留",
        ResidueKind.EmptyFolder => "空目录残留",
        ResidueKind.BrokenStartup => "启动项残留",
        _ => "空目录树残留"
    };
    public string FullRegistry => $"{HiveName}\\{RegistryPath}";
}

/// <summary>扫描“装了又卸不干净”的痕迹：失效的卸载登记项 + 软件目录里的空文件夹。</summary>
public static class ResidueScanner
{
    private static readonly (RegistryHive hive, RegistryView view, string name)[] UninstallRoots =
    {
        (RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
        (RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
        (RegistryHive.CurrentUser,  RegistryView.Default,  @"Software\Microsoft\Windows\CurrentVersion\Uninstall")
    };

    /// <summary>
    /// 扫描“装了又卸不干净”的痕迹：失效的卸载登记项 + 软件目录里的空文件夹。
    /// <paramref name="includeOtherDrives"/> = true 时，除系统盘的常见安装目录外，还会看其他固定磁盘
    /// （每个盘根下的一级目录 + 盘内的 Program Files / Program Files (x86) / ProgramData）。
    /// 注册表部分与盘符无关，始终覆盖所有磁盘。
    /// </summary>
    public static List<ResidueItem> Scan(IProgress<string> progress, CancellationToken ct, bool includeOtherDrives = false)
    {
        var list = new List<ResidueItem>();

        progress?.Report("正在检查卸载登记项…");
        foreach (var (hive, view, path) in UninstallRoots)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var root = baseKey.OpenSubKey(path);
                if (root == null) continue;

                foreach (var sub in root.GetSubKeyNames())
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        using var k = root.OpenSubKey(sub);
                        if (k == null) continue;

                        var name = k.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        if ((int?)k.GetValue("SystemComponent") == 1) continue;
                        if (!string.IsNullOrEmpty(k.GetValue("ParentKeyName") as string)) continue;
                        if (!string.IsNullOrEmpty(k.GetValue("ParentDisplayName") as string)) continue;
                        // 补丁/更新包（ReleaseType 或 “Update for …”）不是软件本体，删了会让补丁记录错乱，直接放过
                        if (!string.IsNullOrEmpty(k.GetValue("ReleaseType") as string)) continue;
                        if (LooksLikePatch(name)) continue;

                        var location = k.GetValue("InstallLocation") as string;
                        var uninstall = k.GetValue("UninstallString") as string;
                        var icon = k.GetValue("DisplayIcon") as string;

                        string missing = null;
                        if (!string.IsNullOrWhiteSpace(location))
                        {
                            var loc = location.Trim().Trim('"').TrimEnd('\\');
                            if (!Directory.Exists(loc) && !File.Exists(loc))
                                missing = "安装目录已不存在：" + loc;
                        }

                        if (missing == null && !string.IsNullOrWhiteSpace(uninstall))
                        {
                            var exe = ExtractExe(uninstall);
                            // 只有拿到完整路径才判断存在性，避免把 “MsiExec.exe /X{...}” 之类误判为残留
                            if (exe != null && Path.IsPathRooted(exe) && !File.Exists(exe))
                                missing = "卸载程序已不存在：" + exe;
                        }

                        if (missing == null && !string.IsNullOrWhiteSpace(icon))
                        {
                            var ic = icon.Trim('"').Split(',')[0].Trim();
                            if (Path.IsPathRooted(ic) && ic.Length > 3 && !File.Exists(ic) && !Directory.Exists(ic) &&
                                (ic.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || ic.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
                                missing = "图标文件已不存在：" + ic;
                        }

                        if (missing == null) continue;

                        list.Add(new ResidueItem
                        {
                            Name = name.Trim(),
                            Publisher = (k.GetValue("Publisher") as string ?? "").Trim(),
                            Kind = ResidueKind.BrokenEntry,
                            HiveName = hive == RegistryHive.LocalMachine ? "HKLM" : "HKCU",
                            RegistryPath = path + "\\" + sub,
                            View = view == RegistryView.Registry32 ? "32" : "64",
                            TargetPath = (string.IsNullOrWhiteSpace(location) ? "" : location.Trim().Trim('"')),
                            Detail = missing
                        });
                    }
                    catch (Exception ex) { Log.Warn($"[残留] 读取 {path}\\{sub} 失败：{ex.Message}"); }
                }
            }
            catch (Exception ex) { Log.Warn($"[残留] 打开 {hive}\\{path} 失败：{ex.Message}"); }
        }

        progress?.Report($"卸载登记项检查完成：发现 {list.Count} 项残留");

        progress?.Report("正在检查启动文件夹里的快捷方式…");
        foreach (var (folder, label) in StartupFolders())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                foreach (var lnk in Directory.GetFiles(folder, "*.lnk"))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        if (!TryResolveShortcut(lnk, out var target, out var args)) continue;
                        if (string.IsNullOrWhiteSpace(target)) continue;
                        // 目标写成 %ProgramFiles%\… 这类环境变量时先展开再判断
                        var expanded = Environment.ExpandEnvironmentVariables(target.Trim().Trim('"'));
                        if (File.Exists(expanded) || Directory.Exists(expanded)) continue;

                        list.Add(new ResidueItem
                        {
                            Name = Path.GetFileNameWithoutExtension(lnk),
                            Kind = ResidueKind.BrokenStartup,
                            TargetPath = lnk,
                            Detail = "指向的程序已不存在 → " + expanded + (args.Length > 0 ? " " + args : "")
                        });
                    }
                    catch (Exception ex) { Log.Warn($"[残留] 读取快捷方式 {lnk} 失败：{ex.Message}"); }
                }
            }
            catch (Exception ex) { Log.Warn($"[残留] 扫描启动文件夹 {folder} 失败：{ex.Message}"); }
        }

        progress?.Report($"启动文件夹检查完成：累计 {list.Count} 项残留");
        var roots = EmptyScanRoots(includeOtherDrives).ToList();
        int rootsDone = 0;
        foreach (var (root, other) in roots)
        {
            ct.ThrowIfCancellationRequested();
            rootsDone++;
            progress?.Report($"正在扫描目录（{rootsDone}/{roots.Count}）：{root}　已发现 {list.Count} 项");
            // 其他盘：只盘点根一级目录与盘内常见安装目录；盘根那一层再跳过系统目录 / 回收站 / 用户目录
            bool isDriveRoot = Path.GetPathRoot(root).TrimEnd('\\')
                .Equals(root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
            var skip = (other && isDriveRoot) ? OtherDriveSkipNames : null;

            try
            {
                foreach (var dir in Directory.GetDirectories(root))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        if (PathUtil.IsReparsePoint(dir)) continue;
                        var info = new DirectoryInfo(dir);
                        if (skip != null && skip.Contains(info.Name)) continue;
                        // 系统/共享组件目录一律不碰（Microsoft、Common Files、Package Cache 等）
                        if (IsProtectedName(info.Name)) continue;

                        int entries = Directory.GetFileSystemEntries(dir).Length;
                        if (entries == 0)
                        {
                            // 只报告一天以上没动过的空目录，避免误伤正在初始化中的目录
                            if ((DateTime.Now - info.LastWriteTime).TotalDays < 1) continue;
                            list.Add(new ResidueItem
                            {
                                Name = info.Name,
                                Kind = ResidueKind.EmptyFolder,
                                TargetPath = dir,
                                OnOtherDrive = other,
                                Detail = $"空文件夹，最后修改 {info.LastWriteTime:yyyy-MM-dd}"
                            });
                            continue;
                        }

                        if (!Directory.Exists(dir)) continue;
                        // 整棵目录树里一个文件都没有（只剩空子目录）→ 空目录树残留
                        if (IsFileFree(dir, out int nodes, out string why))
                        {
                            if ((DateTime.Now - info.LastWriteTime).TotalDays < 7) continue;
                            list.Add(new ResidueItem
                            {
                                Name = info.Name,
                                Kind = ResidueKind.EmptyTree,
                                TargetPath = dir,
                                OnOtherDrive = other,
                                Detail = $"整树无任何文件（{nodes} 个空子目录），最后修改 {info.LastWriteTime:yyyy-MM-dd}"
                            });
                            continue;
                        }
                    }
                    catch { }
                }
            }
            catch (Exception ex) { Log.Warn($"[残留] 扫描 {root} 失败：{ex.Message}"); }
        }

        return list.OrderBy(i => i.Kind).ThenBy(i => i.Name).ToList();
    }

    /// <summary>系统/共享组件目录名，绝不列为残留、绝不删除。</summary>
    private static readonly HashSet<string> ProtectedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Windows", "WindowsApps", "Common Files", "Windows Defender",
        "Windows Defender Advanced Threat Protection", "Package Cache", "Installer",
        "ModifiableWindowsApps", "WindowsPowerShell", "Windows NT", "System32",
        "Packages", "Temp", "TempState", "dotnet", "Microsoft.NET", "Application Data",
        "Desktop", "Documents", "Downloads", "Programs", "Apps",
        // 系统功能性目录：空了也会自动重建，但删掉容易让对应组件/服务报错，一律只读
        "SoftwareDistribution", "ssh", "Uninstall Information", "VirtualStore", "speech",
        "Reference Assemblies", "Publishers", "CatRoot", "CatRoot2", "SystemCertificates",
        "Crypto", "RSA", "NetworkList", "Group Policy", "Windows Defender Advanced Threat Protection"
    };

    private static bool IsProtectedName(string name)
    {
        if (ProtectedNames.Contains(name)) return true;
        // 系统组件常用前缀：Microsoft*/Windows*/USO*（更新协调器）/PeerDistRepub（分支缓存）
        foreach (var prefix in ProtectedPrefixes)
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static readonly string[] ProtectedPrefixes = { "Microsoft", "Windows", "USO", "PeerDist", "WinSxS" };

    /// <summary>
    /// 判断目录树里是否存在任何文件（或任何联结/符号链接）。有空文件或联结就返回 false（不动）。
    /// 节点数超过上限也返回 false，避免在大目录树上耗时。
    /// </summary>
    private static bool IsFileFree(string dir, out int dirCount, out string why)
    {
        dirCount = 0;
        why = null;
        var stack = new Stack<string>();
        stack.Push(dir);
        int visited = 0;
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (++visited > 5000) { why = "节点过多"; return false; }
            FileSystemInfo[] items;
            try { items = new DirectoryInfo(cur).GetFileSystemInfos(); }
            catch { why = "读取失败"; return false; }
            foreach (var fi in items)
            {
                if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) { why = "含联结"; return false; }
                if (fi is DirectoryInfo) { if (!IsProtectedName(fi.Name)) { stack.Push(fi.FullName); dirCount++; } }
                else { why = "含文件：" + fi.Name; return false; }
            }
        }
        return true;
    }

    private static string SystemDriveRoot()
        => Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? @"C:\";

    /// <summary>两个启动文件夹：当前用户 + 所有用户（公共）。</summary>
    private static IEnumerable<(string path, string label)> StartupFolders()
    {
        foreach (var (folder, label) in new[]
                 {
                     (Environment.GetFolderPath(Environment.SpecialFolder.Startup), "当前用户启动文件夹"),
                     (Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), "公共启动文件夹")
                 })
            if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder))
                yield return (folder, label);
    }

    /// <summary>该路径是否落在某个启动文件夹里（删除时用它做最后一道校验）。</summary>
    private static bool IsInStartupFolder(string path)
    {
        foreach (var (folder, _) in StartupFolders())
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(path))?.TrimEnd('\\') ?? "";
            if (string.Equals(dir, folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>
    /// 解析 .lnk 的目标和参数（走 WScript.Shell 的 IShellLink）；解析失败返回 false。
    /// </summary>
    private static bool TryResolveShortcut(string lnk, out string target, out string args)
    {
        target = args = "";
        try
        {
            var t = Type.GetTypeFromProgID("WScript.Shell");
            if (t == null) return false;
            dynamic shell = Activator.CreateInstance(t);
            dynamic sc = shell.CreateShortcut(lnk);
            target = (string)(sc.TargetPath ?? "");
            args = (string)(sc.Arguments ?? "");
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"[残留] 解析快捷方式失败 {lnk}：{ex.Message}");
            return false;
        }
    }

    /// <summary>系统盘以外、盘根一级目录里绝不看的名字（系统目录 / 回收站 / 用户目录等）。</summary>
    private static readonly HashSet<string> OtherDriveSkipNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "$RECYCLE.BIN", "System Volume Information", "Recovery", "Config.Msi", "Windows",
        "Program Files", "Program Files (x86)", "ProgramData", "Users", "PerfLogs",
        "$WinREAgent", "Documents and Settings", "MSOCache", "Intel", "AMD", "NVIDIA",
        "Documents and Settings", "pagefile.sys", "swapfile.sys"
    };

    private static IEnumerable<(string path, bool other)> EmptyScanRoots(bool includeOtherDrives)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string N(string p) => (p ?? "").TrimEnd('\\');

        foreach (var p in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                     Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                     Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                     Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs")
                 })
            if (!string.IsNullOrEmpty(p) && Directory.Exists(p) && seen.Add(N(p)))
                yield return (p, false);

        if (!includeOtherDrives) yield break;

        var sys = N(SystemDriveRoot());
        foreach (var d in FixedDrives())
        {
            if (string.Equals(N(d), sys, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var sub in new[] { "", "Program Files", "Program Files (x86)", "ProgramData" })
            {
                var p = sub.Length == 0 ? d : Path.Combine(d, sub);
                if (!Directory.Exists(p)) continue;
                if (!seen.Add(N(p))) continue;
                yield return (p, true);
            }
        }
    }

    /// <summary>本机所有就绪的固定磁盘（不含 U 盘 / 光驱 / 网络盘）。</summary>
    private static IEnumerable<string> FixedDrives()
    {
        DriveInfo[] all;
        try { all = DriveInfo.GetDrives(); }
        catch { yield break; }
        foreach (var d in all)
        {
            bool ok;
            try { ok = d.DriveType == DriveType.Fixed && d.IsReady; }
            catch { ok = false; }
            if (ok) yield return d.RootDirectory.FullName;
        }
    }

    /// <summary>补丁、更新包、语言包之类的登记项（不是可卸载的软件本体）。</summary>
    private static bool LooksLikePatch(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var n = name.Trim();
        foreach (var prefix in new[]
                 {
                     "Update for ", "Security Update for ", "Hotfix for ", "Service Pack for ",
                     "更新程序", "安全更新", "修补程序", "用于 "
                 })
            if (n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        return n.StartsWith("KB", StringComparison.OrdinalIgnoreCase) && n.Length >= 8;
    }

    /// <summary>从 UninstallString 里取出可执行文件路径（可能带引号和参数）；裸文件名按 System32 解析。</summary>
    private static string ExtractExe(string uninstallString)
    {
        var s = uninstallString.Trim();
        if (s.Length == 0) return null;

        string exe;
        if (s.StartsWith("\""))
        {
            int end = s.IndexOf('"', 1);
            if (end <= 1) return null;
            exe = s.Substring(1, end - 1);
        }
        else
        {
            int exeIdx = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exeIdx > 0) exe = s.Substring(0, exeIdx + 4).Trim();
            else
            {
                int space = s.IndexOf(' ');
                exe = space > 0 ? s.Substring(0, space) : s;
            }
        }

        // "MsiExec.exe /X{...}" 这类没有写全路径的，去 System32 里找
        if (!exe.Contains('\\') && !exe.Contains('/'))
        {
            var sys32 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), exe);
            if (File.Exists(sys32)) return sys32;
        }
        return exe;
    }

    /// <summary>删除残留项：注册表项先导出备份再删；空目录只删空的那个。</summary>
    public static bool Delete(ResidueItem item, out string error)
    {
        error = null;
        try
        {
            if (item.Kind == ResidueKind.BrokenStartup)
            {
                if (!File.Exists(item.TargetPath)) return true;
                if (!item.TargetPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                { error = "不是快捷方式文件，已跳过"; return false; }
                if (!IsInStartupFolder(item.TargetPath))
                { error = "不在启动文件夹里，已跳过"; return false; }
                // 删前再解析一次：目标要是又回来了（重装了软件），就不动它
                if (TryResolveShortcut(item.TargetPath, out var t, out _) && !string.IsNullOrWhiteSpace(t))
                {
                    var expanded = Environment.ExpandEnvironmentVariables(t.Trim().Trim('"'));
                    if (File.Exists(expanded) || Directory.Exists(expanded))
                    { error = "目标已恢复存在（" + expanded + "），已跳过"; return false; }
                }
                // 不直接删：丢进本程序的启动项隔离区，可在「开机启动项」页恢复
                if (!StartupItems.QuarantineFile(item.TargetPath, out var qerr))
                { error = "移到隔离区失败：" + qerr; return false; }
                Log.Info("[残留] 失效启动项已移入隔离区：" + item.TargetPath);
                return true;
            }

            if (item.Kind == ResidueKind.EmptyTree)
            {
                if (!Directory.Exists(item.TargetPath)) return true;
                if (PathUtil.IsDriveRoot(item.TargetPath)) { error = "目标是磁盘根目录，已跳过"; return false; }
                if (PathUtil.IsReparsePoint(item.TargetPath)) { error = "目标是联结或符号链接，已跳过"; return false; }
                if (!IsFileFree(item.TargetPath, out _, out string why))
                {
                    error = "目录里出现了文件或联结（" + why + "），已跳过";
                    Log.Warn($"[残留] 跳过空目录树 {item.TargetPath}：{why}");
                    return false;
                }
                var name = Path.GetFileName(item.TargetPath.TrimEnd('\\'));
                if (IsProtectedName(name)) { error = "目录名在系统保护名单里，已跳过"; return false; }
                Directory.Delete(item.TargetPath, recursive: true);
                Log.Info("[残留] 删除空目录树：" + item.TargetPath);
                return true;
            }

            if (item.Kind == ResidueKind.EmptyFolder)
            {
                if (!Directory.Exists(item.TargetPath)) return true;
                if (PathUtil.IsDriveRoot(item.TargetPath)) { error = "目标是磁盘根目录，已跳过"; return false; }
                if (PathUtil.IsReparsePoint(item.TargetPath)) { error = "目标是联结或符号链接，已跳过"; return false; }
                if (Directory.GetFileSystemEntries(item.TargetPath).Length != 0) { error = "目录已不为空，已跳过"; return false; }
                Directory.Delete(item.TargetPath, false);
                Log.Info("[残留] 删除空目录：" + item.TargetPath);
                return true;
            }

            // 注册表残留：先备份
            var backupDir = Path.Combine(AppConfig.Dir, "regbackup");
            Directory.CreateDirectory(backupDir);
            var safeName = string.Concat(item.Name.Where(c => !Path.GetInvalidFileNameChars().Contains(c))).Trim();
            if (safeName.Length > 40) safeName = safeName.Substring(0, 40);
            var file = Path.Combine(backupDir, $"residue_{DateTime.Now:yyyyMMdd_HHmmss}_{safeName}.reg");

            var export = ShellUtil.RunCmdAsync($"reg export \"{item.FullRegistry}\" \"{file}\" /y").GetAwaiter().GetResult();
            if (export.code != 0)
                Log.Warn($"[残留] 注册表导出失败（继续删除）：{export.output.Trim()}");

            var hive = item.HiveName == "HKLM" ? RegistryHive.LocalMachine : RegistryHive.CurrentUser;
            var view = item.View == "32" ? RegistryView.Registry32 : RegistryView.Registry64;
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var key = baseKey.OpenSubKey(item.RegistryPath, writable: true);
            if (key == null) { error = "注册表项已不存在"; return false; }
            key.Close();
            baseKey.DeleteSubKeyTree(item.RegistryPath, throwOnMissingSubKey: false);

            Log.Info($"[残留] 已删除注册表项 {item.FullRegistry}（备份：{file}）");
            return true;
        }
        catch (UnauthorizedAccessException) { error = "权限不足（需要管理员）"; return false; }
        catch (Exception ex) { error = ex.Message; return false; }
    }
}
