using System.Text.Json;
using Microsoft.Win32;
using PcCleaner.Core;

namespace PcCleaner.Clean;

public enum StartupSource
{
    Registry,
    StartupFolder
}

public sealed class StartupItem
{
    public string Name { get; set; } = string.Empty;
    public string Command { get; set; } = string.Empty;
    public StartupSource Source { get; set; }
    /// <summary>展示用位置，如 HKLM\Run（64 位）/ 用户启动文件夹。</summary>
    public string Location { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;

    // 注册表项需要的信息
    public string HiveName { get; set; } = "HKCU";
    public string RegistryPath { get; set; } = string.Empty;
    public string View { get; set; } = "64";
    public string ValueName { get; set; } = string.Empty;

    // 启动文件夹需要的信息
    public string FilePath { get; set; } = string.Empty;
    public bool IsCommonFolder { get; set; }

    public string SourceText => Source == StartupSource.Registry ? "注册表" : "启动文件夹";
    public string StatusText => Enabled ? "已启用" : "已禁用（本工具）";

    /// <summary>一句话说明这个自启程序是做什么的（见 StartupHints）。</summary>
    public string Description { get; set; } = string.Empty;
    public StartupAdvice Advice { get; set; } = StartupAdvice.Unknown;
    public string AdviceText => StartupHints.AdviceText(Advice);
}

/// <summary>
/// 开机启动项：读写 Run/RunOnce 注册表与启动文件夹。
/// “禁用”不是删除，而是把条目搬到本工具的隔离区，随时可以恢复。
/// </summary>
public static class StartupItems
{
    private const string QuarantineKey = @"Software\PcCleaner\DisabledStartup";
    private static string DisabledFolder => Path.Combine(AppConfig.Dir, "disabled_startup");
    private static string DisabledFileMap => Path.Combine(AppConfig.Dir, "disabled_startup_files.json");

    private static readonly (RegistryHive hive, RegistryView view, string path, string label)[] RunKeys =
    {
        (RegistryHive.CurrentUser, RegistryView.Default, @"Software\Microsoft\Windows\CurrentVersion\Run", @"HKCU\Run"),
        (RegistryHive.CurrentUser, RegistryView.Default, @"Software\Microsoft\Windows\CurrentVersion\RunOnce", @"HKCU\RunOnce"),
        (RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", @"HKLM\Run（64 位）"),
        (RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce", @"HKLM\RunOnce（64 位）"),
        (RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", @"HKLM\Run（32 位）")
    };

    public static List<StartupItem> Scan(CancellationToken ct)
    {
        var list = new List<StartupItem>();

        foreach (var (hive, view, path, label) in RunKeys)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var key = baseKey.OpenSubKey(path);
                if (key == null) continue;

                foreach (var valueName in key.GetValueNames())
                {
                    ct.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(valueName)) continue;
                    var command = key.GetValue(valueName)?.ToString() ?? "";
                    if (command.Length == 0) continue;

                    list.Add(new StartupItem
                    {
                        Name = valueName,
                        Command = command,
                        Source = StartupSource.Registry,
                        Location = label,
                        Enabled = true,
                        HiveName = hive == RegistryHive.LocalMachine ? "HKLM" : "HKCU",
                        RegistryPath = path,
                        View = view == RegistryView.Registry32 ? "32" : "64",
                        ValueName = valueName
                    });
                }
            }
            catch (Exception ex) { Log.Warn($"[启动项] 读取 {label} 失败：{ex.Message}"); }
        }

        // 被本工具禁用的注册表项
        try
        {
            using var q = Registry.CurrentUser.OpenSubKey(QuarantineKey);
            if (q != null)
            {
                foreach (var name in q.GetSubKeyNames())
                {
                    using var item = q.OpenSubKey(name);
                    if (item == null) continue;
                    list.Add(new StartupItem
                    {
                        Name = item.GetValue("Name") as string ?? name,
                        Command = item.GetValue("Command") as string ?? "",
                        Source = StartupSource.Registry,
                        Location = item.GetValue("Location") as string ?? "注册表",
                        Enabled = false,
                        HiveName = item.GetValue("Hive") as string ?? "HKCU",
                        RegistryPath = item.GetValue("Path") as string ?? "",
                        View = item.GetValue("View") as string ?? "64",
                        ValueName = item.GetValue("ValueName") as string ?? name
                    });
                }
            }
        }
        catch (Exception ex) { Log.Warn("[启动项] 读取禁用记录失败：" + ex.Message); }

        // 启动文件夹
        var map = LoadFileMap();
        foreach (var (folder, isCommon) in new[]
                 {
                     (Environment.GetFolderPath(Environment.SpecialFolder.Startup), false),
                     (Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), true)
                 })
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) continue;
            try
            {
                foreach (var file in Directory.GetFiles(folder))
                {
                    var fi = new FileInfo(file);
                    if (fi.Name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                    list.Add(new StartupItem
                    {
                        Name = Path.GetFileNameWithoutExtension(file),
                        Command = file,
                        Source = StartupSource.StartupFolder,
                        Location = isCommon ? "公共启动文件夹" : "用户启动文件夹",
                        Enabled = true,
                        FilePath = file,
                        IsCommonFolder = isCommon
                    });
                }
            }
            catch (Exception ex) { Log.Warn("[启动项] 读取启动文件夹失败：" + ex.Message); }
        }

        // 被禁用的启动文件夹项
        foreach (var kv in map)
        {
            if (!File.Exists(kv.Key)) continue;
            list.Add(new StartupItem
            {
                Name = Path.GetFileNameWithoutExtension(kv.Key),
                Command = kv.Value,
                Source = StartupSource.StartupFolder,
                Location = "启动文件夹（已禁用）",
                Enabled = false,
                FilePath = kv.Key,
                IsCommonFolder = kv.Value.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), StringComparison.OrdinalIgnoreCase)
            });
        }

        return list
            .OrderBy(i => i.Source)
            .ThenBy(i => i.Location)
            .ThenBy(i => i.Name)
            .ToList();
    }

    /// <summary>取出这个自启项真正会运行的 exe（注册表解析命令行，启动文件夹解析 .lnk）。</summary>
    public static string TargetExe(StartupItem item)
    {
        if (item.Source == StartupSource.StartupFolder)
        {
            var lnk = File.Exists(item.FilePath) ? item.FilePath : item.Command;
            if (!string.IsNullOrEmpty(lnk) && lnk.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && File.Exists(lnk))
                return ShortcutResolver.TryResolve(lnk, out var t, out _) && t.Length > 0
                    ? Environment.ExpandEnvironmentVariables(t.Trim('"'))
                    : "";
            return lnk ?? "";
        }

        var cmd = (item.Command ?? "").Trim();
        if (cmd.Length == 0) return "";
        if (cmd.StartsWith("\""))
        {
            int end = cmd.IndexOf('"', 1);
            if (end > 1) return Environment.ExpandEnvironmentVariables(cmd.Substring(1, end - 1));
        }
        int exeIdx = cmd.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIdx > 0) return Environment.ExpandEnvironmentVariables(cmd.Substring(0, exeIdx + 4));
        int space = cmd.IndexOf(' ');
        return Environment.ExpandEnvironmentVariables(space > 0 ? cmd.Substring(0, space) : cmd);
    }

    /// <summary>扫描后统一补上「功能说明 + 建议」，UI 与命令行都能直接读。</summary>
    public static List<StartupItem> ScanWithHints(CancellationToken ct)
    {
        var list = Scan(ct);
        foreach (var it in list)
        {
            var (summary, advice) = StartupHints.Describe(it);
            it.Description = summary;
            it.Advice = advice;
        }
        return list;
    }

    public static bool Disable(StartupItem item, out string error)
    {
        error = null;
        try
        {
            if (item.Source == StartupSource.Registry)
            {
                var hive = item.HiveName == "HKLM" ? RegistryHive.LocalMachine : RegistryHive.CurrentUser;
                var view = item.View == "32" ? RegistryView.Registry32 : RegistryView.Registry64;
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var runKey = baseKey.OpenSubKey(item.RegistryPath, writable: true);
                if (runKey == null) { error = "启动项所在注册表键不存在"; return false; }

                var value = runKey.GetValue(item.ValueName);
                if (value == null) { error = "启动项已被删除"; return false; }
                var kind = runKey.GetValueKind(item.ValueName);

                using var q = Registry.CurrentUser.CreateSubKey(QuarantineKey);
                using var entry = q.CreateSubKey(QuarantineName(item));
                entry.SetValue("Name", item.Name);
                entry.SetValue("Command", value.ToString());
                entry.SetValue("Kind", (int)kind);
                entry.SetValue("Hive", item.HiveName);
                entry.SetValue("Path", item.RegistryPath);
                entry.SetValue("View", item.View);
                entry.SetValue("ValueName", item.ValueName);
                entry.SetValue("Location", item.Location);

                runKey.DeleteValue(item.ValueName, throwOnMissingValue: false);
                Log.Info($"[启动项] 已禁用 {item.Location} · {item.Name}");
                return true;
            }

            if (!File.Exists(item.FilePath)) { error = "启动文件已不存在"; return false; }
            if (!QuarantineFile(item.FilePath, out var qerr)) { error = qerr; return false; }
            Log.Info($"[启动项] 已禁用启动文件夹项 {item.Name}");
            return true;
        }
        catch (UnauthorizedAccessException) { error = "权限不足（需要管理员）"; return false; }
        catch (Exception ex) { error = ex.Message; return false; }
    }

    /// <summary>
    /// 把启动文件夹里的一个文件搬进本程序隔离区，并记下原路径（可在「开机启动项」页恢复）。
    /// 「卸载残留」删失效启动项时也走这里，保证"删了还能还原"。
    /// </summary>
    public static bool QuarantineFile(string filePath, out string error)
    {
        error = null;
        try
        {
            if (!File.Exists(filePath)) { error = "文件已不存在"; return false; }
            Directory.CreateDirectory(DisabledFolder);
            var dest = Path.Combine(DisabledFolder, Path.GetFileName(filePath));
            if (File.Exists(dest))
                dest = Path.Combine(DisabledFolder, DateTime.Now.Ticks + "_" + Path.GetFileName(filePath));
            File.Move(filePath, dest);

            var map = LoadFileMap();
            map[dest] = filePath;
            SaveFileMap(map);
            Log.Info("[启动项] 已移入隔离区：" + filePath + " → " + dest);
            return true;
        }
        catch (UnauthorizedAccessException) { error = "权限不足（需要管理员）"; return false; }
        catch (Exception ex) { error = ex.Message; return false; }
    }

    public static bool Enable(StartupItem item, out string error)
    {
        error = null;
        try
        {
            if (item.Source == StartupSource.Registry)
            {
                using var q = Registry.CurrentUser.OpenSubKey(QuarantineKey + "\\" + QuarantineName(item));
                if (q == null) { error = "找不到禁用记录"; return false; }

                var hive = item.HiveName == "HKLM" ? RegistryHive.LocalMachine : RegistryHive.CurrentUser;
                var view = item.View == "32" ? RegistryView.Registry32 : RegistryView.Registry64;
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var runKey = baseKey.CreateSubKey(item.RegistryPath);
                if (runKey == null) { error = "无法写入注册表"; return false; }

                var command = q.GetValue("Command")?.ToString() ?? item.Command;
                var kind = (RegistryValueKind)((int?)q.GetValue("Kind") ?? (int)RegistryValueKind.String);
                runKey.SetValue(item.ValueName, command, kind);

                Registry.CurrentUser.DeleteSubKeyTree(QuarantineKey + "\\" + QuarantineName(item), throwOnMissingSubKey: false);
                Log.Info($"[启动项] 已恢复 {item.Location} · {item.Name}");
                return true;
            }

            var map = LoadFileMap();
            var src = map.FirstOrDefault(kv => kv.Value == item.FilePath).Key;
            if (src == null || !File.Exists(src)) { error = "找不到被禁用的启动文件"; return false; }

            var dir = Path.GetDirectoryName(item.FilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (File.Exists(item.FilePath)) { error = "目标位置已有同名文件"; return false; }
            File.Move(src, item.FilePath);

            map.Remove(src);
            SaveFileMap(map);
            Log.Info($"[启动项] 已恢复启动文件夹项 {item.Name}");
            return true;
        }
        catch (UnauthorizedAccessException) { error = "权限不足（需要管理员）"; return false; }
        catch (Exception ex) { error = ex.Message; return false; }
    }

    /// <summary>删除启动项（注册表直接删值，启动文件夹删除文件），不可撤销。</summary>
    public static bool Delete(StartupItem item, out string error)
    {
        error = null;
        try
        {
            if (!item.Enabled) return DisableDelete(item, out error);

            if (item.Source == StartupSource.Registry)
            {
                var hive = item.HiveName == "HKLM" ? RegistryHive.LocalMachine : RegistryHive.CurrentUser;
                var view = item.View == "32" ? RegistryView.Registry32 : RegistryView.Registry64;
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var runKey = baseKey.OpenSubKey(item.RegistryPath, writable: true);
                runKey?.DeleteValue(item.ValueName, throwOnMissingValue: false);
                return true;
            }

            File.Delete(item.FilePath);
            return true;
        }
        catch (Exception ex) { error = ex.Message; return false; }
    }

    private static bool DisableDelete(StartupItem item, out string error)
    {
        error = null;
        try
        {
            if (item.Source == StartupSource.Registry)
            {
                Registry.CurrentUser.DeleteSubKeyTree(QuarantineKey + "\\" + QuarantineName(item), throwOnMissingSubKey: false);
                return true;
            }
            var map = LoadFileMap();
            var src = map.FirstOrDefault(kv => kv.Value == item.FilePath).Key;
            if (src != null && File.Exists(src)) File.Delete(src);
            if (src != null) { map.Remove(src); SaveFileMap(map); }
            return true;
        }
        catch (Exception ex) { error = ex.Message; return false; }
    }

    private static string QuarantineName(StartupItem item)
    {
        var raw = $"{item.HiveName}|{item.View}|{item.RegistryPath}|{item.ValueName}";
        var bytes = System.Text.Encoding.UTF8.GetBytes(raw);
        return Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(bytes)).Substring(0, 16);
    }

    private static Dictionary<string, string> LoadFileMap()
    {
        try
        {
            if (File.Exists(DisabledFileMap))
                return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(DisabledFileMap))
                       ?? new Dictionary<string, string>();
        }
        catch { }
        return new Dictionary<string, string>();
    }

    private static void SaveFileMap(Dictionary<string, string> map)
    {
        try
        {
            Directory.CreateDirectory(AppConfig.Dir);
            File.WriteAllText(DisabledFileMap, JsonSerializer.Serialize(map));
        }
        catch (Exception ex) { Log.Warn("保存启动项禁用记录失败：" + ex.Message); }
    }
}
