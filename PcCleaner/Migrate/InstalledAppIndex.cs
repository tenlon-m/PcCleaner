using Microsoft.Win32;
using PcCleaner.Core;

namespace PcCleaner.Migrate;

public sealed class InstalledApp
{
    public string Name { get; set; } = string.Empty;
    public string Publisher { get; set; } = string.Empty;
    public string InstallLocation { get; set; } = string.Empty;
    public string UninstallString { get; set; } = string.Empty;
    /// <summary>例如 HKLM\SOFTWARE\...\Uninstall\{GUID}</summary>
    public string KeyPath { get; set; } = string.Empty;
    public long EstimatedSizeKB { get; set; }

    public long EstimatedSizeBytes => EstimatedSizeKB * 1024;
}

/// <summary>已安装软件索引（读注册表 Uninstall 项），用于判断某个目录是不是“安装版软件”。</summary>
public static class InstalledAppIndex
{
    private static readonly (RegistryHive hive, string prefix, string path)[] Sources =
    {
        (RegistryHive.LocalMachine, "HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
        (RegistryHive.LocalMachine, "HKLM", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
        (RegistryHive.CurrentUser, "HKCU", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
    };

    public static List<InstalledApp> Load()
    {
        var list = new List<InstalledApp>();
        foreach (var (hive, prefix, path) in Sources)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
                using var uninstall = baseKey.OpenSubKey(path);
                if (uninstall == null) continue;

                foreach (var subName in uninstall.GetSubKeyNames())
                {
                    try
                    {
                        using var sub = uninstall.OpenSubKey(subName);
                        if (sub == null) continue;

                        var name = sub.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(name)) continue;

                        var app = new InstalledApp
                        {
                            Name = name.Trim(),
                            Publisher = (sub.GetValue("Publisher") as string ?? string.Empty).Trim(),
                            InstallLocation = NormalizeLocation(sub.GetValue("InstallLocation") as string),
                            UninstallString = (sub.GetValue("UninstallString") as string ?? string.Empty).Trim(),
                            KeyPath = $@"{prefix}\{path}\{subName}"
                        };

                        if (sub.GetValue("EstimatedSize") is int kb && kb > 0) app.EstimatedSizeKB = kb;
                        list.Add(app);
                    }
                    catch { /* 单个子键读失败忽略 */ }
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"读取注册表卸载项失败（{prefix}\\{path}）：{ex.Message}");
            }
        }
        return list;
    }

    private static string NormalizeLocation(string location)
    {
        if (string.IsNullOrWhiteSpace(location)) return string.Empty;
        try
        {
            var p = location.Trim().Trim('"');
            if (!Path.IsPathRooted(p)) return string.Empty;
            return PathUtil.Norm(p);
        }
        catch { return string.Empty; }
    }

    /// <summary>按安装目录匹配（取最长匹配），匹配不到再按名称兜底。</summary>
    public static InstalledApp FindByPath(List<InstalledApp> apps, string folder)
    {
        var target = PathUtil.Norm(folder);
        if (string.IsNullOrEmpty(target)) return null;

        InstalledApp best = null;
        int bestLen = 0;
        foreach (var app in apps)
        {
            if (string.IsNullOrEmpty(app.InstallLocation)) continue;
            if (PathUtil.IsUnder(target, app.InstallLocation) || PathUtil.IsUnder(app.InstallLocation, target))
            {
                if (app.InstallLocation.Length > bestLen)
                {
                    bestLen = app.InstallLocation.Length;
                    best = app;
                }
            }
        }
        if (best != null) return best;

        // 目录名与软件名一致时兜底（例如 Program Files\Notepad++）
        string folderName;
        try { folderName = new DirectoryInfo(folder).Name; } catch { return null; }
        foreach (var app in apps)
        {
            if (string.IsNullOrWhiteSpace(app.Name)) continue;
            if (string.Equals(app.Name, folderName, StringComparison.OrdinalIgnoreCase) ||
                app.Name.StartsWith(folderName, StringComparison.OrdinalIgnoreCase))
            {
                if (app.InstallLocation.Length > bestLen)
                {
                    bestLen = app.InstallLocation.Length;
                    best = app;
                }
            }
        }
        return best;
    }
}
