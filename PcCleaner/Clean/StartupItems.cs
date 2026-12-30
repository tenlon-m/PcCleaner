using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Win32;
using PcCleaner.Core;

namespace PcCleaner.Clean;

public enum StartupSource
{
    Registry,
    StartupFolder,
    ScheduledTask,
    Service,
    Winlogon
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

    // 计划任务 / 服务需要的信息
    /// <summary>计划任务完整路径，如 \Microsoft\Windows\Foo\Bar。</summary>
    public string TaskName { get; set; } = string.Empty;
    public string ServiceName { get; set; } = string.Empty;
    /// <summary>补充说明：服务的启动方式、任务的触发条件。</summary>
    public string Detail { get; set; } = string.Empty;

    /// <summary>系统关键组件（登录外壳等）：只展示，本工具不提供禁用/删除。</summary>
    public bool Protected { get; set; }
    public string ProtectedReason { get; set; } = string.Empty;

    public string SourceText => Source switch
    {
        StartupSource.Registry => "注册表",
        StartupSource.StartupFolder => "启动文件夹",
        StartupSource.ScheduledTask => "计划任务",
        StartupSource.Service => "系统服务",
        StartupSource.Winlogon => "登录外壳",
        _ => "未知"
    };
    public string StatusText => Protected ? "系统组件（不可禁用）"
        : Enabled ? "已启用" : "已禁用";

    /// <summary>一句话说明这个自启程序是做什么的（见 StartupHints）。</summary>
    public string Description { get; set; } = string.Empty;
    public StartupAdvice Advice { get; set; } = StartupAdvice.Unknown;
    public string AdviceText => StartupHints.AdviceText(Advice);
}

/// <summary>
/// 开机启动项：注册表 Run/RunOnce、启动文件夹、计划任务、第三方自动启动服务、Winlogon 登录外壳。
/// “禁用”不是删除：注册表项与启动文件搬进本工具的隔离区、服务只改启动类型并记下原值，随时可以恢复。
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

        // 计划任务（开机/登录触发的那部分）
        list.AddRange(ScanScheduledTasks(ct));

        // 第三方自动启动服务（Microsoft 自家服务不列，避免一屏几百行吓人）
        list.AddRange(ScanServices(ct));

        // 登录外壳（Winlogon）：只展示，禁止本工具改动
        list.AddRange(ScanWinlogon());

        return list
            .OrderBy(i => i.Source)
            .ThenBy(i => i.Location)
            .ThenBy(i => i.Name)
            .ToList();
    }

    // ───────────────────────── 计划任务 ─────────────────────────

    /// <summary>
    /// 计划任务里"开机/登录时触发"的那部分。
    /// 主路径：`schtasks /query /xml ONE` —— 一次调用就能拿到所有任务的完整定义 XML（含 URI、触发条件、
    /// 命令、是否启用），且不需要管理员；读 C:\Windows\System32\Tasks 目录需要管理员，作为兜底。
    /// </summary>
    private static List<StartupItem> ScanScheduledTasks(CancellationToken ct)
    {
        var list = new List<StartupItem>();
        var xml = QueryTasksXml();
        if (string.IsNullOrWhiteSpace(xml)) return ScanScheduledTaskFiles(ct);

        try
        {
            var doc = XDocument.Parse(xml);
            var tasks = doc.Descendants().Where(e => e.Name.LocalName == "Task").ToList();
            foreach (var task in tasks)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var all = task.Descendants().ToList();
                    var uri = all.FirstOrDefault(e => e.Name.LocalName == "URI")?.Value?.Trim() ?? "";
                    if (uri.Length == 0) continue;

                    var triggers = all.Where(e => e.Name.LocalName.EndsWith("Trigger", StringComparison.OrdinalIgnoreCase))
                                      .Select(e => e.Name.LocalName).ToList();
                    var hit = triggers.Where(t => t == "BootTrigger" || t == "LogonTrigger").ToList();
                    if (hit.Count == 0) continue;   // 纯定时任务不算"开机启动项"

                    var enabledNode = all.FirstOrDefault(e => e.Name.LocalName == "Enabled");
                    bool enabled = enabledNode == null || !string.Equals(enabledNode.Value.Trim(), "false", StringComparison.OrdinalIgnoreCase);

                    var exec = all.FirstOrDefault(e => e.Name.LocalName == "Exec");
                    string command, args = "";
                    if (exec != null)
                    {
                        command = ExpandEnvSafe(exec.Elements().FirstOrDefault(e => e.Name.LocalName == "Command")?.Value);
                        args = exec.Elements().FirstOrDefault(e => e.Name.LocalName == "Arguments")?.Value ?? "";
                    }
                    else
                    {
                        command = "（非可执行文件动作：COM 处理器 / 邮件等）";
                    }

                    var folder = Path.GetDirectoryName(uri.TrimStart('\\'));
                    var descNode = NiceText(all.FirstOrDefault(e => e.Name.LocalName == "Description")?.Value);
                    var triggerText = (hit.Contains("BootTrigger") ? "开机时触发" : "") +
                                      (hit.Contains("LogonTrigger") ? (hit.Contains("BootTrigger") ? " + 登录时触发" : "登录时触发") : "");

                    list.Add(new StartupItem
                    {
                        Name = Path.GetFileName(uri.TrimEnd('\\')),
                        Command = (command + (args.Length > 0 ? " " + args : "")).Trim(),
                        Source = StartupSource.ScheduledTask,
                        Location = string.IsNullOrEmpty(folder) ? @"\（任务根目录）" : "\\" + folder,
                        Enabled = enabled,
                        TaskName = uri,
                        Detail = triggerText + (string.IsNullOrWhiteSpace(descNode) ? "" : "；" + descNode.Trim())
                    });
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }
        }
        catch (Exception ex) { Log.Warn("[启动项] 解析计划任务 XML 失败：" + ex.Message); }
        return list;
    }

    /// <summary>schtasks 一次性导出全部任务 XML；失败返回空串。</summary>
    private static string QueryTasksXml()
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("schtasks.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                // schtasks 的 /xml 输出按控制台代码页走；中文系统上按 UTF8 读会乱码，这里交给系统默认
                StandardOutputEncoding = System.Text.Encoding.UTF8
            };
            psi.ArgumentList.Add("/query");
            psi.ArgumentList.Add("/xml");
            psi.ArgumentList.Add("ONE");

            using var p = System.Diagnostics.Process.Start(psi);
            if (p == null) return "";
            var read = p.StandardOutput.ReadToEndAsync();
            p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(60000)) { try { p.Kill(); } catch { } return ""; }
            var text = read.GetAwaiter().GetResult();
            // 有的系统输出过大被截断；只有当它确实是 XML 才用
            return text.TrimStart().StartsWith("<", StringComparison.Ordinal) ? text : "";
        }
        catch (Exception ex) { Log.Warn("[启动项] schtasks 导出失败：" + ex.Message); return ""; }
    }

    /// <summary>兜底：直接读任务定义文件（需要管理员，Release 版是提权运行的）。</summary>
    private static List<StartupItem> ScanScheduledTaskFiles(CancellationToken ct)
    {
        var list = new List<StartupItem>();
        var tasksDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "Tasks");
        if (!Directory.Exists(tasksDir)) return list;

        var bootLogon = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "BootTrigger", "LogonTrigger" };

        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(tasksDir, "*", SearchOption.AllDirectories).ToList(); }
        catch (Exception ex) { Log.Warn("[启动项] 枚举计划任务失败：" + ex.Message); return list; }

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var doc = XDocument.Load(file, LoadOptions.None);
                var all = doc.Descendants().ToList();

                var triggers = all.Where(e => e.Name.LocalName.EndsWith("Trigger", StringComparison.OrdinalIgnoreCase))
                                  .Select(e => e.Name.LocalName).ToList();
                var hit = triggers.Where(t => bootLogon.Contains(t)).ToList();
                if (hit.Count == 0) continue;

                var enabledNode = all.FirstOrDefault(e => e.Name.LocalName == "Enabled");
                bool enabled = enabledNode == null || !string.Equals(enabledNode.Value.Trim(), "false", StringComparison.OrdinalIgnoreCase);

                var exec = all.FirstOrDefault(e => e.Name.LocalName == "Exec");
                string command, args = "";
                if (exec != null)
                {
                    command = ExpandEnvSafe(exec.Elements().FirstOrDefault(e => e.Name.LocalName == "Command")?.Value);
                    args = exec.Elements().FirstOrDefault(e => e.Name.LocalName == "Arguments")?.Value ?? "";
                }
                else
                {
                    command = "（非可执行文件动作：COM 处理器 / 邮件等）";
                }

                var rel = file.Substring(tasksDir.Length).TrimStart('\\');
                var taskName = "\\" + rel;
                var folder = Path.GetDirectoryName(rel);
                var descNode = NiceText(all.FirstOrDefault(e => e.Name.LocalName == "Description")?.Value);

                list.Add(new StartupItem
                {
                    Name = Path.GetFileName(rel),
                    Command = (command + (args.Length > 0 ? " " + args : "")).Trim(),
                    Source = StartupSource.ScheduledTask,
                    Location = string.IsNullOrEmpty(folder) ? @"\（任务根目录）" : "\\" + folder,
                    Enabled = enabled,
                    TaskName = taskName,
                    Detail = (hit.Contains("BootTrigger") ? "开机时触发" : "") +
                             (hit.Contains("LogonTrigger") ? (hit.Contains("BootTrigger") ? " + 登录时触发" : "登录时触发") : "") +
                             (string.IsNullOrWhiteSpace(descNode) ? "" : "；" + descNode.Trim())
                });
            }
            catch (OperationCanceledException) { throw; }
            catch { /* 单个任务 XML 读不了就跳过，不能因此整页失败 */ }
        }
        return list;
    }

    // ───────────────────────── 第三方服务 ─────────────────────────

    private static string DisabledServicesFile => Path.Combine(AppConfig.Dir, "disabled_services.json");

    /// <summary>
    /// 第三方"自动启动"服务（Start=2）以及被本工具改过的（Start=4，记录在 disabled_services.json）。
    /// Microsoft 自家服务（ImagePath 在 %SystemRoot%\ 下）不列：它们几乎都删不掉也不该动，
    /// 列出来只会把真正的第三方服务埋掉。
    /// </summary>
    private static List<StartupItem> ScanServices(CancellationToken ct)
    {
        var list = new List<StartupItem>();
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
        var ours = LoadDisabledServices();

        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var services = baseKey.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
            if (services == null) return list;

            foreach (var name in services.GetSubKeyNames())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var svc = services.OpenSubKey(name);
                    if (svc == null) continue;

                    var type = svc.GetValue("Type") as int? ?? 0;
                    if ((type & 0x30) == 0) continue;                      // 驱动（内核/文件系统）不是用户态服务
                    var start = svc.GetValue("Start") as int? ?? 3;
                    if (start == 3) continue;                              // 手动启动：要用才起，不算开机自启
                    var image = (svc.GetValue("ImagePath") as string ?? "").Trim();
                    if (image.Length == 0) continue;
                    var exe = ExpandServicePath(image);
                    if (exe.StartsWith(winDir, StringComparison.OrdinalIgnoreCase)) continue;   // Microsoft 自家
                    if (IsMicrosoftOwned(exe)) continue;                                        // Defender 等（装在 ProgramData 里）

                    var display = ResolveIndirect(svc.GetValue("DisplayName") as string);
                    if (string.IsNullOrWhiteSpace(display) || display.StartsWith("@", StringComparison.Ordinal))
                        display = name;
                    var disabledByUs = start == 4 && ours.ContainsKey(name);

                    list.Add(new StartupItem
                    {
                        Name = display,
                        Command = image,
                        Source = StartupSource.Service,
                        Location = @"HKLM\SYSTEM\CurrentControlSet\Services\" + name,
                        Enabled = start != 4,
                        ServiceName = name,
                        Detail = start switch
                        {
                            2 => "自动启动（开机即运行）",
                            4 => disabledByUs ? "已被本工具禁用（可恢复）" : "已被禁用",
                            _ => "启动方式未知"
                        }
                    });
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }
        }
        catch (Exception ex) { Log.Warn("[启动项] 读取服务失败：" + ex.Message); }
        return list;
    }

    private static string ExpandEnvSafe(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        try { return Environment.ExpandEnvironmentVariables(raw.Trim()); } catch { return raw.Trim(); }
    }

    /// <summary>
    /// 任务描述常写成间接字符串：$(@%systemroot%\system32\appidsvc.dll,-202)。
    /// 先展开 %systemroot%，再交给 SHLoadIndirectString 取出真正的文字；取不出来就当没有描述。
    /// </summary>
    private static string NiceText(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var s = raw.Trim();
        if (s.StartsWith("$(", StringComparison.Ordinal) && s.EndsWith(")", StringComparison.Ordinal))
            s = s.Substring(2, s.Length - 3).Trim();
        if (!s.StartsWith("@", StringComparison.Ordinal)) return s;
        s = ExpandEnvSafe(s);
        var resolved = ResolveIndirect(s);
        return resolved.Length > 0 ? resolved : "";
    }

    [System.Runtime.InteropServices.DllImport("shlwapi.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int SHLoadIndirectString(string src, System.Text.StringBuilder buffer, int bufferSize, IntPtr reserved);

    /// <summary>
    /// 很多服务的 DisplayName 是间接字符串（形如 "@C:\...\x.dll,-245"），直接显示没法看。
    /// 用 SHLoadIndirectString 解析成人类可读的名字；解析不出来就返回空，让调用方退回服务名。
    /// </summary>
    private static string ResolveIndirect(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var s = raw.Trim();
        if (!s.StartsWith("@", StringComparison.Ordinal)) return s;
        try
        {
            var sb = new System.Text.StringBuilder(512);
            int hr = SHLoadIndirectString(s, sb, sb.Capacity, IntPtr.Zero);
            return hr == 0 && sb.Length > 0 ? sb.ToString().Trim() : "";
        }
        catch { return ""; }
    }

    /// <summary>判断是不是 Microsoft 自家服务：Defender 之类装在 ProgramData 里，不按路径排除会混进列表。</summary>
    private static bool IsMicrosoftOwned(string exe)
    {
        if (string.IsNullOrEmpty(exe)) return false;
        var p = exe.ToLowerInvariant();
        if (p.Contains(@"\programdata\microsoft\")) return true;
        if (p.Contains(@"\windows defender\")) return true;
        try
        {
            if (!File.Exists(exe)) return false;
            var vi = System.Diagnostics.FileVersionInfo.GetVersionInfo(exe);
            return (vi.CompanyName ?? "").Contains("Microsoft", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>服务的 ImagePath 可能是 "\??\C:\..."、"\SystemRoot\system32\..." 或带引号+参数。</summary>
    private static string ExpandServicePath(string image)    {
        var s = image.Trim();
        if (s.StartsWith("\"", StringComparison.Ordinal))
        {
            var end = s.IndexOf('"', 1);
            if (end > 1) s = s.Substring(1, end - 1);
        }
        else
        {
            var exeIdx = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exeIdx > 0) s = s.Substring(0, exeIdx + 4);
        }
        s = s.Replace(@"\??\", "");
        if (s.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
            s = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), s.Substring(@"\SystemRoot\".Length));
        return Environment.ExpandEnvironmentVariables(s);
    }

    private static Dictionary<string, int> LoadDisabledServices()
    {
        try
        {
            if (File.Exists(DisabledServicesFile))
                return JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(DisabledServicesFile))
                       ?? new Dictionary<string, int>();
        }
        catch { }
        return new Dictionary<string, int>();
    }

    private static void SaveDisabledServices(Dictionary<string, int> map)
    {
        try
        {
            Directory.CreateDirectory(AppConfig.Dir);
            File.WriteAllText(DisabledServicesFile, JsonSerializer.Serialize(map));
        }
        catch (Exception ex) { Log.Warn("保存服务禁用记录失败：" + ex.Message); }
    }

    /// <summary>改服务的 Start 值（4=禁用，2=自动）。用的是注册表，等价于 services.msc 里的启动类型。</summary>
    private static bool SetServiceStart(string serviceName, int start, out string error)
    {
        error = null;
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var svc = baseKey.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + serviceName, writable: true);
            if (svc == null) { error = "找不到这个服务"; return false; }
            svc.SetValue("Start", start, RegistryValueKind.DWord);
            return true;
        }
        catch (UnauthorizedAccessException) { error = "权限不足（改服务启动类型需要管理员）"; return false; }
        catch (Exception ex) { error = ex.Message; return false; }
    }

    // ───────────────────────── 登录外壳（Winlogon）─────────────────────────

    /// <summary>
    /// Winlogon 下的 Shell / Userinit 之类：改错会导致登录后只有黑屏或进不了桌面，
    /// 所以这里只读展示、一律 Protected，本工具不提供禁用/删除。
    /// </summary>
    private static List<StartupItem> ScanWinlogon()
    {
        var list = new List<StartupItem>();
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon");
            if (key == null) return list;

            foreach (var (valueName, what) in new[]
                     {
                         ("Shell", "登录后要启动的外壳程序（正常是 explorer.exe）"),
                         ("Userinit", "登录时先执行的初始化程序（正常是 userinit.exe）"),
                         ("AppSetup", "旧式登录脚本入口（正常为空）"),
                         ("TaskMan", "旧式任务管理器替换项（正常为空）"),
                         ("GinaDLL", "自定义登录界面 DLL（部分安全软件会写）")
                     })
            {
                var val = (key.GetValue(valueName) as string ?? "").Trim();
                if (val.Length == 0) continue;
                list.Add(new StartupItem
                {
                    Name = valueName,
                    Command = val,
                    Source = StartupSource.Winlogon,
                    Location = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon",
                    Enabled = true,
                    Protected = true,
                    ProtectedReason = "登录外壳配置，改错会进不了桌面",
                    Detail = what
                });
            }
        }
        catch (Exception ex) { Log.Warn("[启动项] 读取 Winlogon 失败：" + ex.Message); }
        return list;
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
        // 服务的 ImagePath 带 \??\ 前缀或 \SystemRoot\ 简写，先还原成真路径
        if (item.Source == StartupSource.Service) return ExpandServicePath(cmd);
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
        if (item.Protected)
        {
            error = "这是系统关键组件（" + item.ProtectedReason + "），本工具不提供禁用，请用系统自带工具并自行确认风险";
            return false;
        }
        try
        {
            if (item.Source == StartupSource.ScheduledTask)
                return SetTaskEnabled(item, false, out error);

            if (item.Source == StartupSource.Service)
            {
                var map = LoadDisabledServices();
                if (!map.ContainsKey(item.ServiceName))
                {
                    var cur = CurrentServiceStart(item.ServiceName);
                    if (cur < 0) { error = "读不到这个服务的启动类型"; return false; }
                    map[item.ServiceName] = cur;
                }
                if (!SetServiceStart(item.ServiceName, 4, out error)) return false;
                SaveDisabledServices(map);
                Log.Info($"[启动项] 已禁用服务 {item.ServiceName}（原启动类型 {map[item.ServiceName]}，已记录可恢复）");
                return true;
            }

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
        if (item.Protected)
        {
            error = "这是系统关键组件（" + item.ProtectedReason + "），本工具不改动它";
            return false;
        }
        try
        {
            if (item.Source == StartupSource.ScheduledTask)
                return SetTaskEnabled(item, true, out error);

            if (item.Source == StartupSource.Service)
            {
                var svcMap = LoadDisabledServices();
                var start = svcMap.TryGetValue(item.ServiceName, out var old) ? old : 2;
                if (!SetServiceStart(item.ServiceName, start, out error)) return false;
                svcMap.Remove(item.ServiceName);
                SaveDisabledServices(svcMap);
                Log.Info($"[启动项] 已恢复服务 {item.ServiceName} 的启动类型为 {start}");
                return true;
            }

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
        if (item.Protected)
        {
            error = "这是系统关键组件（" + item.ProtectedReason + "），本工具不提供删除";
            return false;
        }
        try
        {
            if (item.Source == StartupSource.ScheduledTask)
            {
                var (code, output) = RunSchtasks("/Delete", item.TaskName, null);
                if (code != 0) { error = "删除计划任务失败：" + FirstLine(output); return false; }
                Log.Info("[启动项] 已删除计划任务 " + item.TaskName);
                return true;
            }
            // 服务不提供"删除"：删服务注册项属于破坏性操作，只允许禁用
            if (item.Source == StartupSource.Service)
            {
                error = "服务只支持禁用/恢复，不提供删除（删服务注册项属于破坏性操作）";
                return false;
            }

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

    // ───────────────────── 计划任务启停（schtasks） ─────────────────────

    /// <summary>启用/禁用计划任务。任务定义文件不直接改（要重启任务服务才生效、还容易写坏），走 schtasks 官方入口。</summary>
    private static bool SetTaskEnabled(StartupItem item, bool enable, out string error)
    {
        var (code, output) = RunSchtasks("/Change", item.TaskName, enable ? "/ENABLE" : "/DISABLE");
        if (code == 0)
        {
            error = null;
            Log.Info($"[启动项] 已{(enable ? "启用" : "禁用")}计划任务 {item.TaskName}");
            return true;
        }
        error = $"{(enable ? "启用" : "禁用")}计划任务失败：" + FirstLine(output);
        return false;
    }

    /// <summary>调 schtasks.exe（隐藏窗口、不吃管道死锁）。注意参数顺序：/TN "名称" 之后才是动作开关。</summary>
    private static (int code, string output) RunSchtasks(string action, string taskName, string extra)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("schtasks.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };
            psi.ArgumentList.Add(action);
            psi.ArgumentList.Add("/TN");
            psi.ArgumentList.Add(taskName);
            if (!string.IsNullOrEmpty(extra)) psi.ArgumentList.Add(extra);
            psi.ArgumentList.Add("/F");

            using var p = System.Diagnostics.Process.Start(psi);
            if (p == null) return (-1, "无法启动 schtasks.exe");
            var outText = p.StandardOutput.ReadToEndAsync();
            var errText = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(20000)) { try { p.Kill(); } catch { } return (-1, "schtasks.exe 超时"); }
            var text = (outText.GetAwaiter().GetResult() + "\n" + errText.GetAwaiter().GetResult()).Trim();
            return (p.ExitCode, text);
        }
        catch (Exception ex) { return (-1, ex.Message); }
    }

    /// <summary>schtasks 的错误信息常在第二行（第一行是"错误: ..."），显示前两行足够定位。</summary>
    private static string FirstLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "（无输出）";
        var lines = text.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return string.Join(" ", lines.Take(2)).Trim();
    }

    private static int CurrentServiceStart(string serviceName)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var svc = baseKey.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + serviceName);
            return svc?.GetValue("Start") as int? ?? -1;
        }
        catch { return -1; }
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
