using Microsoft.Win32;
using PcCleaner.Core;

namespace PcCleaner.Clean;

/// <summary>控制面板「程序和功能」里的一条记录（来自注册表 Uninstall 项）。</summary>
public sealed class InstalledProgram
{
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string Publisher { get; set; } = string.Empty;
    public string InstallDate { get; set; } = string.Empty;      // 原始 20240115 / 2024-01-15
    public string InstallLocation { get; set; } = string.Empty;
    public string UninstallString { get; set; } = string.Empty;
    public string QuietUninstallString { get; set; } = string.Empty;
    public long EstimatedSizeKB { get; set; }

    public string HiveName { get; set; } = "HKLM";               // HKLM / HKCU
    public string RegistryPath { get; set; } = string.Empty;     // Software\Microsoft\...\Uninstall\xxx
    public string View { get; set; } = "64";                     // 64 / 32
    public string SubKeyName { get; set; } = string.Empty;

    public bool IsSystemComponent { get; set; }
    public bool IsUpdate { get; set; }

    public long EstimatedSizeBytes => EstimatedSizeKB * 1024;
    public string FullRegistry => $"{HiveName}\\{RegistryPath}";

    /// <summary>能不能从本程序发起卸载（有卸载命令、且不是系统组件/补丁）。</summary>
    public bool CanUninstall => !IsSystemComponent && !IsUpdate && !string.IsNullOrWhiteSpace(UninstallString);

    public string SizeText => EstimatedSizeKB > 0 ? Fmt.Size(EstimatedSizeBytes) : "";

    public string DateText
    {
        get
        {
            var d = InstallDate.Replace("-", "").Trim();
            if (d.Length == 8 && int.TryParse(d, out _))
                return $"{d.Substring(0, 4)}-{d.Substring(4, 2)}-{d.Substring(6, 2)}";
            return InstallDate;
        }
    }

    /// <summary>是不是 MSI 安装（卸载命令里是 MsiExec，带 GUID 时可以直接改成静默参数）。</summary>
    public bool IsMsi => UninstallString.IndexOf("msiexec", StringComparison.OrdinalIgnoreCase) >= 0;

    public string Note
    {
        get
        {
            if (IsSystemComponent) return "系统组件，只读";
            if (IsUpdate) return "补丁/更新包，只读";
            if (string.IsNullOrWhiteSpace(UninstallString)) return "没有卸载命令（只能手动删）";
            if (IsMsi) return "MSI 安装包";
            return "";
        }
    }
}

/// <summary>读取注册表里登记的所有已安装程序。</summary>
public static class InstalledPrograms
{
    private static readonly (RegistryHive hive, string hiveName, RegistryView view, string path)[] Roots =
    {
        (RegistryHive.LocalMachine, "HKLM", RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
        (RegistryHive.LocalMachine, "HKLM", RegistryView.Registry32, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
        (RegistryHive.CurrentUser,  "HKCU", RegistryView.Default,  @"Software\Microsoft\Windows\CurrentVersion\Uninstall"),
    };

    public static List<InstalledProgram> Load()
    {
        var list = new List<InstalledProgram>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (hive, hiveName, view, path) in Roots)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var root = baseKey.OpenSubKey(path);
                if (root == null) continue;

                foreach (var sub in root.GetSubKeyNames())
                {
                    try
                    {
                        using var k = root.OpenSubKey(sub);
                        if (k == null) continue;

                        var name = (k.GetValue("DisplayName") as string ?? "").Trim();
                        if (string.IsNullOrWhiteSpace(name)) continue;

                        var p = new InstalledProgram
                        {
                            Name = name,
                            Version = (k.GetValue("DisplayVersion") as string ?? "").Trim(),
                            Publisher = (k.GetValue("Publisher") as string ?? "").Trim(),
                            InstallDate = (k.GetValue("InstallDate") as string ?? "").Trim(),
                            InstallLocation = (k.GetValue("InstallLocation") as string ?? "").Trim().Trim('"'),
                            UninstallString = (k.GetValue("UninstallString") as string ?? "").Trim(),
                            QuietUninstallString = (k.GetValue("QuietUninstallString") as string ?? "").Trim(),
                            HiveName = hiveName,
                            RegistryPath = path + "\\" + sub,
                            View = view == RegistryView.Registry32 ? "32" : "64",
                            SubKeyName = sub,
                            IsSystemComponent = (int?)k.GetValue("SystemComponent") == 1,
                            IsUpdate = !string.IsNullOrEmpty(k.GetValue("ParentKeyName") as string)
                                       || !string.IsNullOrEmpty(k.GetValue("ParentDisplayName") as string)
                                       || !string.IsNullOrEmpty(k.GetValue("ReleaseType") as string)
                                       || LooksLikePatch(name)
                        };

                        if (k.GetValue("EstimatedSize") is int kb && kb > 0) p.EstimatedSizeKB = kb;

                        // 同一软件在 32/64 位视图各登记一份时，只留体积信息更全的那条
                        var key = name + "|" + p.Publisher + "|" + p.Version;
                        if (!seen.Add(key)) continue;

                        list.Add(p);
                    }
                    catch (Exception ex) { Log.Warn($"[卸载] 读取 {path}\\{sub} 失败：{ex.Message}"); }
                }
            }
            catch (Exception ex) { Log.Warn($"[卸载] 打开 {hiveName}\\{path} 失败：{ex.Message}"); }
        }

        return list.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>补丁、更新包之类的登记项（不是可卸载的软件本体）。</summary>
    public static bool LooksLikePatch(string name)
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

    // ---------------- 残留匹配用的“关键字” ----------------

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "microsoft", "windows", "corporation", "corp", "inc", "ltd", "co", "gmbh", "llc", "limited",
        "technologies", "technology", "software", "system", "systems", "update", "updates", "setup",
        "installer", "runtime", "client", "server", "driver", "service", "services", "component",
        "components", "library", "framework", "package", "packages", "app", "application", "applications",
        "the", "for", "and", "with", "pro", "plus", "free", "trial", "version", "edition", "x86", "x64",
        "arm64", "helper", "tool", "tools", "utility", "utilities", "agent", "module", "plugin", "plugins",
        "redistributable", "redist", "core", "desktop", "studio", "manager", "player", "viewer", "editor"
    };

    /// <summary>把软件名/发布者拆成可用于匹配目录名与注册表项的关键词（太通用的词直接丢掉）。</summary>
    public static List<string> Tokens(InstalledProgram p)
    {
        var tokens = new List<string>();
        void Add(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return;
            foreach (var raw in s.Split(new[] { ' ', '-', '_', '.', ',', '(', ')', '[', ']', '/', '\\', '+', '：', ':' },
                         StringSplitOptions.RemoveEmptyEntries))
            {
                var t = new string(raw.Where(char.IsLetterOrDigit).ToArray());
                if (t.Length < 3 || t.Length > 24) continue;
                if (t.All(char.IsDigit)) continue;
                if (StopWords.Contains(t)) continue;
                if (!tokens.Contains(t, StringComparer.OrdinalIgnoreCase)) tokens.Add(t);
            }
        }

        Add(p.Name);
        Add(p.Publisher);
        // 发布者名字通常就是厂商目录名（Google / JetBrains / Tencent），单独补一份
        return tokens.Take(6).ToList();
    }
}
