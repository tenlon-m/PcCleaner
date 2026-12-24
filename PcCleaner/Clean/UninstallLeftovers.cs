using Microsoft.Win32;
using PcCleaner.Core;

namespace PcCleaner.Clean;

public enum LeftoverKind
{
    Registry,
    Folder,
    UninstallEntry
}

/// <summary>卸载后可能剩下的东西：注册表键、安装目录、卸载登记项。</summary>
public sealed class LeftoverItem
{
    public LeftoverKind Kind { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;          // 目录路径，或 HKLM\... 注册表全路径
    public string Detail { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public bool IsProtected { get; set; }
    public string ProtectedReason { get; set; } = string.Empty;

    // 注册表用
    public string HiveName { get; set; } = "HKLM";
    public string RegistryPath { get; set; } = string.Empty;
    public string View { get; set; } = "64";

    public string KindText => Kind switch
    {
        LeftoverKind.Registry => "注册表键",
        LeftoverKind.UninstallEntry => "卸载登记项",
        _ => "文件夹"
    };

    public string SizeText => SizeBytes > 0 ? Fmt.Size(SizeBytes) : "";
}

/// <summary>
/// 卸载之后扫残留：按软件名/发布者的关键词，找同名的注册表键、同名的安装目录、以及没删干净的卸载登记项。
/// 规则刻意保守：只在「一级目录名就是该软件」时整目录列为候选，厂商目录（如 Software\Google）绝不整体列入。
/// </summary>
public static class UninstallLeftoverScanner
{
    /// <summary>这些顶层键/目录名永远不当残留（系统或共享组件）。</summary>
    private static readonly HashSet<string> ProtectedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Windows", "WindowsApps", "Windows NT", "WindowsPowerShell", "Common Files",
        "Package Cache", "Installer", "ModifiableWindowsApps", "System32", "SysWOW64", "Temp", "TempState",
        "Packages", "dotnet", "Microsoft.NET", "Desktop", "Documents", "Downloads", "Pictures", "Music",
        "Videos", "Programs", "Apps", "Classes", "Policies", "Clients", "RegisteredApplications",
        "SoftwareDistribution", "ssh", "Uninstall Information", "VirtualStore", "speech", "CatRoot",
        "CatRoot2", "SystemCertificates", "Crypto", "RSA", "NetworkList", "Group Policy",
        "Application Data", "Local Settings", "Start Menu", "Startup", "Intel", "NVIDIA Corporation",
        "AMD", "Realtek", "WOW6432Node"
    };

    private static bool IsProtectedName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        if (ProtectedNames.Contains(name)) return true;
        foreach (var prefix in new[] { "Microsoft", "Windows", "WinSxS", "USO", "PeerDist" })
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    // ---------------- 扫描 ----------------

    public static List<LeftoverItem> Scan(InstalledProgram p, IProgress<string> progress, CancellationToken ct)
    {
        var found = new List<LeftoverItem>();
        var productTokens = ProductTokens(p);
        var allTokens = InstalledPrograms.Tokens(p);
        if (productTokens.Count == 0 && allTokens.Count == 0) return found;

        progress?.Report("正在检查注册表残留…");
        ScanRegistry(p, productTokens, allTokens, found, ct);

        progress?.Report("正在检查卸载登记项…");
        ScanUninstallEntries(p, productTokens, found, ct);

        progress?.Report("正在检查磁盘上的残留目录…");
        ScanFolders(p, productTokens, found, progress, ct);

        return found
            .GroupBy(i => (i.Kind, i.Path), (k, g) => g.First())
            .OrderBy(i => i.Kind).ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>产品名里的关键词（不含发布者，避免把整个厂商目录当成残留）。</summary>
    private static List<string> ProductTokens(InstalledProgram p)
    {
        var probe = new InstalledProgram { Name = p.Name, Publisher = "" };
        return InstalledPrograms.Tokens(probe);
    }

    private static void ScanRegistry(InstalledProgram p, List<string> productTokens, List<string> allTokens,
        List<LeftoverItem> found, CancellationToken ct)
    {
        var roots = new (RegistryHive hive, string hiveName, RegistryView view, string path)[]
        {
            (RegistryHive.CurrentUser,  "HKCU", RegistryView.Default,  @"Software"),
            (RegistryHive.LocalMachine, "HKLM", RegistryView.Registry64, @"SOFTWARE"),
            (RegistryHive.LocalMachine, "HKLM", RegistryView.Registry32, @"SOFTWARE\WOW6432Node")
        };

        foreach (var (hive, hiveName, view, rootPath) in roots)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var root = baseKey.OpenSubKey(rootPath);
                if (root == null) continue;

                foreach (var level1 in root.GetSubKeyNames())
                {
                    ct.ThrowIfCancellationRequested();
                    if (IsProtectedName(level1)) continue;
                    if (level1.Equals("Microsoft", StringComparison.OrdinalIgnoreCase)) continue;

                    // 一级键名本身就是产品名 → 整键候选（如 HKCU\Software\Notepad++）
                    if (productTokens.Count > 0 && ContainsToken(level1, productTokens))
                    {
                        found.Add(new LeftoverItem
                        {
                            Kind = LeftoverKind.Registry,
                            Name = level1,
                            Path = $"{hiveName}\\{rootPath}\\{level1}",
                            HiveName = hiveName,
                            RegistryPath = rootPath + "\\" + level1,
                            View = view == RegistryView.Registry32 ? "32" : "64",
                            Detail = "注册表键名与软件名一致"
                        });
                        continue;
                    }

                    // 厂商键（Google / JetBrains…）：只看下一级，绝不删厂商键本身
                    bool vendorLike = allTokens.Count > 0 && ContainsToken(level1, allTokens);
                    if (!vendorLike) continue;

                    string[] children;
                    try { using var l1 = root.OpenSubKey(level1); children = l1?.GetSubKeyNames() ?? Array.Empty<string>(); }
                    catch { continue; }

                    foreach (var level2 in children)
                    {
                        if (IsProtectedName(level2)) continue;
                        if (!ContainsToken(level2, allTokens)) continue;
                        found.Add(new LeftoverItem
                        {
                            Kind = LeftoverKind.Registry,
                            Name = level2,
                            Path = $"{hiveName}\\{rootPath}\\{level1}\\{level2}",
                            HiveName = hiveName,
                            RegistryPath = $"{rootPath}\\{level1}\\{level2}",
                            View = view == RegistryView.Registry32 ? "32" : "64",
                            Detail = $"在厂商键 {level1} 下"
                        });
                    }
                }
            }
            catch (Exception ex) { Log.Warn($"[卸载残留] 扫描 {hiveName}\\{rootPath} 失败：{ex.Message}"); }
        }
    }

    private static void ScanUninstallEntries(InstalledProgram p, List<string> productTokens, List<LeftoverItem> found, CancellationToken ct)
    {
        var roots = new (RegistryHive hive, string hiveName, RegistryView view, string path)[]
        {
            (RegistryHive.LocalMachine, "HKLM", RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (RegistryHive.LocalMachine, "HKLM", RegistryView.Registry32, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (RegistryHive.CurrentUser,  "HKCU", RegistryView.Default,  @"Software\Microsoft\Windows\CurrentVersion\Uninstall")
        };

        foreach (var (hive, hiveName, view, rootPath) in roots)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var root = baseKey.OpenSubKey(rootPath);
                if (root == null) continue;

                foreach (var sub in root.GetSubKeyNames())
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        using var k = root.OpenSubKey(sub);
                        if (k == null) continue;
                        var display = (k.GetValue("DisplayName") as string ?? "").Trim();

                        bool match = (display.Length > 0 && ContainsToken(display, productTokens))
                                     || ContainsToken(sub, productTokens);
                        if (!match) continue;

                        // 就是当前这条记录：卸载程序没删掉自己的登记项
                        bool self = string.Equals(sub, p.SubKeyName, StringComparison.OrdinalIgnoreCase)
                                    && string.Equals(hiveName, p.HiveName, StringComparison.OrdinalIgnoreCase)
                                    && string.Equals(view == RegistryView.Registry32 ? "32" : "64", p.View, StringComparison.OrdinalIgnoreCase);

                        found.Add(new LeftoverItem
                        {
                            Kind = LeftoverKind.UninstallEntry,
                            Name = display.Length > 0 ? display : sub,
                            Path = $"{hiveName}\\{rootPath}\\{sub}",
                            HiveName = hiveName,
                            RegistryPath = rootPath + "\\" + sub,
                            View = view == RegistryView.Registry32 ? "32" : "64",
                            Detail = self ? "这条卸载登记项还在（卸载程序没删掉它）" : "同名软件的卸载登记项"
                        });
                    }
                    catch { }
                }
            }
            catch (Exception ex) { Log.Warn($"[卸载残留] 扫描卸载登记项失败：{ex.Message}"); }
        }
    }

    private static void ScanFolders(InstalledProgram p, List<string> productTokens,
        List<LeftoverItem> found, IProgress<string> progress, CancellationToken ct)
    {
        // 1. 注册表登记的安装目录还在，就一定要列出来（不依赖关键词，中文名<3字也能命中）
        if (!string.IsNullOrWhiteSpace(p.InstallLocation) && Directory.Exists(p.InstallLocation))
        {
            AddFolder(found, p.InstallLocation, "注册表登记的安装目录还在", ct);
        }

        if (productTokens.Count == 0) return;

        var roots = new (string path, int depth, string label)[]
        {
            (Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), 1, "Program Files"),
            (Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), 1, "Program Files (x86)"),
            (Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), 2, "ProgramData"),
            (Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), 2, "AppData\\Local"),
            (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"), 1, "AppData\\Local\\Programs"),
            (Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), 2, "AppData\\Roaming")
        };

        foreach (var (root, depth, label) in roots)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            progress?.Report($"正在检查 {label}…");

            string[] level1;
            try { level1 = Directory.GetDirectories(root); }
            catch { continue; }

            foreach (var d1 in level1)
            {
                ct.ThrowIfCancellationRequested();
                var name1 = Path.GetFileName(d1);
                if (IsProtectedName(name1)) continue;

                if (ContainsToken(name1, productTokens))
                {
                    AddFolder(found, d1, $"{label} 下的同名目录", ct);
                    continue;
                }

                if (depth < 2) continue;
                string[] level2;
                try { level2 = Directory.GetDirectories(d1); }
                catch { continue; }

                foreach (var d2 in level2)
                {
                    ct.ThrowIfCancellationRequested();
                    var name2 = Path.GetFileName(d2);
                    if (IsProtectedName(name2)) continue;
                    if (!ContainsToken(name2, productTokens)) continue;
                    AddFolder(found, d2, $"{label}\\{name1} 下", ct);
                }
            }
        }
    }

    private static void AddFolder(List<LeftoverItem> found, string path, string detail, CancellationToken ct)
    {
        var name = Path.GetFileName(path.TrimEnd('\\'));
        var item = new LeftoverItem
        {
            Kind = LeftoverKind.Folder,
            Name = name,
            Path = path,
            Detail = detail
        };

        // 目录级保护：系统/根目录一律不删；系统联结、保护名单里的名字也不删
        if (IsStructuralProtected(path))
        {
            item.IsProtected = true;
            item.ProtectedReason = "系统目录或盘根，禁止删除";
        }
        else if (PathUtil.IsReparsePoint(path))
        {
            item.IsProtected = true;
            item.ProtectedReason = "是目录联结/符号链接，不在这里删";
        }
        else if (IsProtectedName(name))
        {
            item.IsProtected = true;
            item.ProtectedReason = "名称在系统保护名单里";
        }

        // 体积只做参考，算不出来（占用/无权限）就当未知，不影响删除
        if (!item.IsProtected)
        {
            try
            {
                var stat = PathUtil.Measure(path, ct);
                item.SizeBytes = stat.Size;
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        found.Add(item);
    }

    /// <summary>
    /// 结构性保护：只拦「系统目录、盘根、各类用户/程序根目录本身」。
    /// 注意不能用 PathGuard.IsDeleteBlocked——它把整个 C:\Users 都算禁止（清理页是目录级删除，规则更严），
    /// 而这里删的是 C:\Users\xxx\AppData\Local\某个软件目录，属于正常卸载残留。
    /// </summary>
    private static bool IsStructuralProtected(string path)
    {
        var p = PathUtil.Norm(path);
        if (string.IsNullOrEmpty(p) || PathUtil.IsDriveRoot(p)) return true;

        var windows = PathUtil.Norm(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        if (PathUtil.IsUnder(p, windows)) return true;

        foreach (var r in new[] { @"C:\$Recycle.Bin", @"C:\System Volume Information", @"C:\Recovery", @"C:\Boot" })
            if (PathUtil.IsUnder(p, r)) return true;

        var profile = PathUtil.Norm(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var users = PathUtil.Norm(Path.GetDirectoryName(profile.TrimEnd('\\')) ?? @"C:\Users");
        var appData = Path.Combine(profile, "AppData");
        var roaming = Path.Combine(appData, "Roaming");
        var localAppData = Path.Combine(appData, "Local");

        var exactRoots = new List<string>
        {
            users, profile, appData, roaming, localAppData,
            Path.Combine(localAppData, "Programs"), Path.Combine(localAppData, "Temp"),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)
        };
        foreach (var root in exactRoots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            if (string.Equals(p, PathUtil.Norm(root), StringComparison.OrdinalIgnoreCase)) return true;
        }

        // 共享组件目录：Program Files\Common Files、WindowsApps
        foreach (var shared in new[]
                 {
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Common Files"),
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Common Files"),
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps")
                 })
            if (!string.IsNullOrWhiteSpace(shared) && PathUtil.IsUnder(p, shared)) return true;

        return false;
    }

    private static bool ContainsToken(string text, List<string> tokens)    {
        if (string.IsNullOrWhiteSpace(text) || tokens.Count == 0) return false;
        foreach (var t in tokens)
            if (text.Contains(t, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    // ---------------- 删除 ----------------

    public static bool Delete(LeftoverItem item, out string error)
    {
        error = null;
        try
        {
            if (item.IsProtected) { error = item.ProtectedReason; return false; }

            if (item.Kind == LeftoverKind.Folder) return DeleteFolder(item.Path, out error);
            return DeleteRegistry(item, out error);
        }
        catch (UnauthorizedAccessException) { error = "权限不足（需要管理员）"; return false; }
        catch (Exception ex) { error = ex.Message; return false; }
    }

    private static bool DeleteFolder(string path, out string error)
    {
        error = null;
        if (!Directory.Exists(path)) return true;
        if (IsStructuralProtected(path)) { error = "系统目录或盘根，禁止删除"; return false; }
        if (PathUtil.IsReparsePoint(path)) { error = "是目录联结/符号链接，已跳过"; return false; }
        if (IsProtectedName(Path.GetFileName(path.TrimEnd('\\')))) { error = "名称在系统保护名单里，已跳过"; return false; }

        // 先丢进回收站（还能捞回来）；回收站不可用（网络盘等）再直接删
        try
        {
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(path,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin,
                Microsoft.VisualBasic.FileIO.UICancelOption.DoNothing);
            Log.Info("[卸载残留] 已删除目录（回收站）：" + path);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"[卸载残留] 丢回收站失败，改为直接删除：{path}（{ex.Message}）");
        }

        Directory.Delete(path, recursive: true);
        Log.Info("[卸载残留] 已删除目录：" + path);
        return true;
    }

    private static bool DeleteRegistry(LeftoverItem item, out string error)
    {
        error = null;
        var backupDir = Path.Combine(AppConfig.Dir, "regbackup");
        Directory.CreateDirectory(backupDir);
        var safeName = string.Concat(item.Name.Where(c => !Path.GetInvalidFileNameChars().Contains(c))).Trim();
        if (safeName.Length > 40) safeName = safeName.Substring(0, 40);
        var file = Path.Combine(backupDir, $"uninst_{DateTime.Now:yyyyMMdd_HHmmss}_{safeName}.reg");

        var export = ShellUtil.RunCmdAsync($"reg export \"{item.Path}\" \"{file}\" /y").GetAwaiter().GetResult();
        if (export.code != 0)
            Log.Warn($"[卸载残留] 注册表导出失败（继续删除）：{export.output.Trim()}");

        var hive = item.HiveName == "HKLM" ? RegistryHive.LocalMachine : RegistryHive.CurrentUser;
        var view = item.View == "32" ? RegistryView.Registry32 : RegistryView.Registry64;

        using var baseKey = RegistryKey.OpenBaseKey(hive, view);
        using (var k = baseKey.OpenSubKey(item.RegistryPath))
        {
            if (k == null) { error = "注册表项已不存在"; return false; }
        }
        baseKey.DeleteSubKeyTree(item.RegistryPath, throwOnMissingSubKey: false);

        Log.Info($"[卸载残留] 已删除注册表项 {item.Path}（备份：{file}）");
        return true;
    }
}

