using Microsoft.Win32;
using PcCleaner.Core;

namespace PcCleaner.Clean;

public sealed class ShellMenuItem
{
    public string Name { get; set; } = string.Empty;
    public string Command { get; set; } = string.Empty;
    public string Scope { get; set; } = string.Empty;
    public string HiveName { get; set; } = "HKCU";
    public string RegistryPath { get; set; } = string.Empty;
    public string View { get; set; } = "64";
    public bool Disabled { get; set; }

    public string StatusText => Disabled ? "已禁用" : "已启用";
}

/// <summary>
/// 资源管理器右键菜单（静态项）：遍历 *\shell、Directory\shell 等位置，
/// 通过写 LegacyDisable 值来禁用/恢复，不改动命令本身，随时可反悔。
/// </summary>
public static class ContextMenuManager
{
    private static readonly (string hive, RegistryView view, string path, string scope)[] Scopes =
    {
        ("HKCU", RegistryView.Default, @"Software\Classes\*\shell", "所有文件"),
        ("HKCU", RegistryView.Default, @"Software\Classes\Directory\shell", "文件夹"),
        ("HKCU", RegistryView.Default, @"Software\Classes\Directory\Background\shell", "文件夹空白处"),
        ("HKCU", RegistryView.Default, @"Software\Classes\Drive\shell", "驱动器"),
        ("HKLM", RegistryView.Registry64, @"SOFTWARE\Classes\*\shell", "所有文件"),
        ("HKLM", RegistryView.Registry64, @"SOFTWARE\Classes\Directory\shell", "文件夹"),
        ("HKLM", RegistryView.Registry64, @"SOFTWARE\Classes\Directory\Background\shell", "文件夹空白处"),
        ("HKLM", RegistryView.Registry64, @"SOFTWARE\Classes\Drive\shell", "驱动器")
    };

    public static List<ShellMenuItem> Scan(CancellationToken ct)
    {
        var list = new List<ShellMenuItem>();

        foreach (var (hiveName, view, path, scope) in Scopes)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var hive = hiveName == "HKLM" ? RegistryHive.LocalMachine : RegistryHive.CurrentUser;
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var shell = baseKey.OpenSubKey(path);
                if (shell == null) continue;

                foreach (var sub in shell.GetSubKeyNames())
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        using var key = shell.OpenSubKey(sub);
                        if (key == null) continue;

                        var name = key.GetValue(null) as string;
                        if (string.IsNullOrWhiteSpace(name)) name = sub;
                        // 名称以 @ 开头的是系统资源字符串（Windows 自带项），不归本工具管
                        if (name.StartsWith("@", StringComparison.Ordinal)) continue;
                        if (name.StartsWith("Windows.", StringComparison.OrdinalIgnoreCase)) continue;

                        string command = "";
                        using (var cmd = key.OpenSubKey("command"))
                            command = cmd?.GetValue(null)?.ToString() ?? "";
                        if (command.Length == 0) continue;

                        bool disabled = key.GetValue("LegacyDisable") != null;

                        list.Add(new ShellMenuItem
                        {
                            Name = name,
                            Command = command,
                            Scope = scope,
                            HiveName = hiveName,
                            RegistryPath = path + "\\" + sub,
                            View = view == RegistryView.Registry32 ? "32" : "64",
                            Disabled = disabled
                        });
                    }
                    catch (Exception ex) { Log.Warn($"[右键菜单] 读取 {path}\\{sub} 失败：{ex.Message}"); }
                }
            }
            catch (Exception ex) { Log.Warn($"[右键菜单] 打开 {hiveName}\\{path} 失败：{ex.Message}"); }
        }

        return list.OrderBy(i => i.Scope).ThenBy(i => i.Name).ToList();
    }

    public static bool SetEnabled(ShellMenuItem item, bool enabled, out string error)
    {
        error = null;
        try
        {
            Backup(item);

            var hive = item.HiveName == "HKLM" ? RegistryHive.LocalMachine : RegistryHive.CurrentUser;
            var view = item.View == "32" ? RegistryView.Registry32 : RegistryView.Registry64;
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var key = baseKey.OpenSubKey(item.RegistryPath, writable: true);
            if (key == null) { error = "注册表项不存在"; return false; }

            if (enabled) key.DeleteValue("LegacyDisable", throwOnMissingValue: false);
            else key.SetValue("LegacyDisable", "", RegistryValueKind.String);

            Log.Info($"[右键菜单] {(enabled ? "启用" : "禁用")} {item.Scope} · {item.Name}");
            return true;
        }
        catch (UnauthorizedAccessException) { error = "权限不足（HKLM 项需要管理员）"; return false; }
        catch (Exception ex) { error = ex.Message; return false; }
    }

    private static void Backup(ShellMenuItem item)
    {
        try
        {
            var dir = Path.Combine(AppConfig.Dir, "regbackup");
            Directory.CreateDirectory(dir);
            var safe = string.Concat(item.Name.Where(c => !Path.GetInvalidFileNameChars().Contains(c))).Trim();
            if (safe.Length > 30) safe = safe.Substring(0, 30);
            var file = Path.Combine(dir, $"ctxmenu_{DateTime.Now:yyyyMMdd_HHmmss}_{safe}.reg");
            ShellUtil.RunCmdAsync($"reg export \"{item.HiveName}\\{item.RegistryPath}\" \"{file}\" /y", 15000)
                .GetAwaiter().GetResult();
        }
        catch (Exception ex) { Log.Warn("[右键菜单] 备份失败：" + ex.Message); }
    }
}
