using Microsoft.Win32;

namespace PcCleaner.Core;

/// <summary>
/// 系统组件识别：判断某个目录是不是 Windows / 运行库 / 系统服务的一部分。
///
/// 三条判据：
///   ① 已知系统目录名单（ProgramData\Microsoft、Package Cache、dotnet、WSL、Edge、Defender、SDK、VS…）；
///   ② 注册表里所有系统服务的 ImagePath 落在哪个目录——服务是按固定路径启动的；
///   ③ 注册表登记的安装根（Windows SDK / Visual Studio / Python / .NET），只用于给出提示，不直接禁止。
///
/// 命中 ① 或 ② 一律禁止迁移：目录被搬走后，服务按 C:\ 原路径找不到程序，系统更新/安装器又会往 C 盘写回，
/// 结果通常是"软件起不来 + C 盘空间自己又长回来"。这两类风险用户自己修不回来，所以不给"继续"的选项。
/// </summary>
public static class SystemGuards
{
    public sealed record DirRef(string Dir, string Label);

    private sealed class Snapshot
    {
        public List<DirRef> Blockers { get; } = new();
        public List<DirRef> Refs { get; } = new();
    }

    private static readonly Lazy<Snapshot> Lazy =
        new(Build, System.Threading.LazyThreadSafetyMode.ExecutionAndPublication);

    private static string Env(string name, string fallback)
    {
        var v = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(v) ? fallback : v;
    }

    private static Snapshot Build()
    {
        var s = new Snapshot();
        var programData = Env("ProgramData", @"C:\ProgramData");
        var pf = Env("ProgramFiles", @"C:\Program Files");
        var pf86 = Env("ProgramFiles(x86)", @"C:\Program Files (x86)");
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        void AddBlocker(string dir, string label)
        {
            var n = PathUtil.Norm(dir);
            if (string.IsNullOrWhiteSpace(n) || n.Length < 4) return;
            try { if (!Directory.Exists(n)) return; } catch { return; }
            if (s.Blockers.Any(b => string.Equals(b.Dir, n, StringComparison.OrdinalIgnoreCase))) return;
            s.Blockers.Add(new DirRef(n, label));
        }

        // ---- ① 已知系统目录 ----
        AddBlocker(Path.Combine(programData, "Microsoft"), "Windows / Defender / Visual Studio 共用的系统数据目录");
        AddBlocker(Path.Combine(programData, "Package Cache"), "Visual Studio / VC++ 运行库的安装缓存（修复、卸载要用）");
        AddBlocker(Path.Combine(programData, "USOShared"), "Windows 更新协调器数据");
        AddBlocker(Path.Combine(programData, "USOPrivate"), "Windows 更新协调器数据");
        AddBlocker(Path.Combine(pf, "dotnet"), ".NET 运行时（系统按固定路径加载）");
        AddBlocker(Path.Combine(pf, "Windows Defender"), "Windows Defender 组件");
        AddBlocker(Path.Combine(pf, "Windows Defender Advanced Threat Protection"), "Microsoft Defender for Endpoint 组件");
        AddBlocker(Path.Combine(pf, "WSL"), "WSL 组件（wslservice 服务）");
        AddBlocker(Path.Combine(pf86, "Windows Kits"), "Windows SDK（注册表 KitsRoot10 指向此处）");
        AddBlocker(Path.Combine(pf86, "Microsoft Visual Studio"), "Visual Studio 安装目录（安装器状态库会写回）");

        // Edge / WebView2：WebView2 运行时被大量程序依赖，Edge 更新服务按固定路径启动
        foreach (var root in new[] { pf, pf86 })
        {
            AddBlocker(Path.Combine(root, @"Microsoft\Edge"), "Microsoft Edge 浏览器");
            AddBlocker(Path.Combine(root, @"Microsoft\EdgeCore"), "Microsoft Edge 内核");
            AddBlocker(Path.Combine(root, @"Microsoft\EdgeUpdate"), "Microsoft Edge 更新服务");
            AddBlocker(Path.Combine(root, @"Microsoft\EdgeWebView"), "WebView2 运行时（大量程序依赖）");
        }
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            AddBlocker(Path.Combine(localAppData, "Microsoft", "EdgeUpdate"), "Microsoft Edge 更新服务");
            AddBlocker(Path.Combine(localAppData, "Microsoft", "EdgeWebView"), "WebView2 运行时（大量程序依赖）");
        }

        // ---- ② 系统服务映像所在目录 ----
        try
        {
            using var services = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
            if (services != null)
            {
                foreach (var name in services.GetSubKeyNames())
                {
                    string image = null;
                    try
                    {
                        using var key = services.OpenSubKey(name);
                        image = key?.GetValue("ImagePath") as string;
                    }
                    catch { }
                    var exe = NormalizeImagePath(image);
                    if (exe == null) continue;
                    var dir = Path.GetDirectoryName(exe);
                    if (string.IsNullOrWhiteSpace(dir)) continue;
                    AddBlocker(dir, $"系统服务 {name} 的程序所在目录");
                }
            }
        }
        catch (Exception ex) { Log.Warn("[系统组件] 读取服务列表失败：" + ex.Message); }

        // ---- ③ 注册表登记的安装根（只提示） ----
        void AddRef(string dir, string label)
        {
            var n = PathUtil.Norm(dir);
            if (string.IsNullOrWhiteSpace(n) || n.Length < 4) return;
            s.Refs.Add(new DirRef(n, label));
        }

        AddRef(ReadString(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows Kits\Installed Roots", "KitsRoot10"), "Windows SDK");
        AddRef(ReadString(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows Kits\Installed Roots", "KitsRoot81"), "Windows SDK 8.1");
        AddRef(ReadString(Registry.LocalMachine, @"SOFTWARE\Microsoft\VisualStudio\Setup", "SharedInstallationPath"), "Visual Studio");
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            foreach (var pythonRoot in new[] { @"SOFTWARE\Python\PythonCore", @"SOFTWARE\WOW6432Node\Python\PythonCore" })
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                    using var core = baseKey.OpenSubKey(pythonRoot);
                    if (core == null) continue;
                    foreach (var ver in core.GetSubKeyNames())
                    {
                        AddRef(ReadString(baseKey, pythonRoot + @"\" + ver + @"\InstallPath", ""), $"Python {ver}");
                    }
                }
                catch { }
            }
        }

        Log.Info($"[系统组件] 已识别 {s.Blockers.Count} 个禁迁目录（含服务映像目录），{s.Refs.Count} 条注册表安装路径");
        return s;
    }

    private static string ReadString(RegistryKey root, string path, string name)
    {
        try
        {
            using var key = root.OpenSubKey(path);
            if (key == null) return null;
            return string.IsNullOrEmpty(name) ? key.GetValue("") as string : key.GetValue(name) as string;
        }
        catch { return null; }
    }

    /// <summary>把服务 ImagePath 规范成可判定的 exe 全路径；判不了或不值得判的返回 null。</summary>
    private static string NormalizeImagePath(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();

        if (s.StartsWith(@"\??\", StringComparison.Ordinal)) s = s.Substring(4);

        var systemRoot = Environment.GetEnvironmentVariable("SystemRoot");
        if (!string.IsNullOrWhiteSpace(systemRoot))
            s = s.Replace(@"\SystemRoot\", systemRoot.TrimEnd('\\') + @"\", StringComparison.OrdinalIgnoreCase);
        else
        {
            if (s.IndexOf(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase) >= 0) return null;
        }

        s = Environment.ExpandEnvironmentVariables(s);

        if (s.StartsWith("\"", StringComparison.Ordinal))
        {
            var end = s.IndexOf('"', 1);
            if (end > 1) s = s.Substring(1, end - 1);
        }
        else
        {
            var idx = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (idx > 0) s = s.Substring(0, idx + 4);
        }

        // 形如 "\System32\drivers\x.sys" 的是系统目录，直接放过
        if (s.StartsWith(@"\", StringComparison.Ordinal) && !s.StartsWith(@"\\", StringComparison.Ordinal)) return null;

        string full;
        try { full = Path.GetFullPath(s); } catch { return null; }
        if (!full.StartsWith(@"C:\", StringComparison.OrdinalIgnoreCase)) return null;

        var windows = PathUtil.Norm(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        if (!string.IsNullOrWhiteSpace(windows) && PathUtil.IsUnder(full, windows)) return null;

        return full;
    }

    /// <summary>该路径是否是系统组件（禁止迁移）。命中时给出人能看懂的原因。</summary>
    public static bool TryBlock(string path, out string reason)
    {
        reason = null;
        var p = PathUtil.Norm(path);
        if (string.IsNullOrWhiteSpace(p)) return false;

        Snapshot s;
        try { s = Lazy.Value; } catch { return false; }

        var hits = new List<string>();
        foreach (var b in s.Blockers)
        {
            if (PathUtil.IsUnder(p, b.Dir)) hits.Add($"{b.Label}");
            else if (PathUtil.IsUnder(b.Dir, p)) hits.Add($"包含{b.Label}");
            if (hits.Count >= 3) break;
        }
        if (hits.Count == 0) return false;

        reason = string.Join("、", hits.Distinct());
        return true;
    }

    /// <summary>注册表把某个软件的安装根登记在这里吗（只作为提示，不禁止迁移）。</summary>
    public static string DescribeRef(string path)
    {
        var p = PathUtil.Norm(path);
        if (string.IsNullOrWhiteSpace(p)) return null;
        Snapshot s;
        try { s = Lazy.Value; } catch { return null; }

        foreach (var r in s.Refs)
        {
            if (PathUtil.IsUnder(p, r.Dir))
                return $"注册表把{r.Label}的安装路径登记为 {r.Dir}，升级或修复可能往 C 盘写回";
        }
        return null;
    }
}
