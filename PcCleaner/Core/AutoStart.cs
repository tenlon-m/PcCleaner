using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Xml.Linq;
using Microsoft.Win32;

namespace PcCleaner.Core;

/// <summary>开机自启的登记方式。计划任务能在最高权限下静默启动，注册表 Run 每次登录会被 UAC 拦一下。</summary>
public enum AutoStartMethod
{
    None = 0,
    Task = 1,
    RunKey = 2
}

public sealed class AutoStartState
{
    public bool Enabled { get; init; }
    public AutoStartMethod Method { get; init; }
    /// <summary>系统里实际登记的目标 exe（可能和当前 exe 不是同一个，说明程序被挪过位置）。</summary>
    public string RegisteredExe { get; init; }
    public string RegisteredArgs { get; init; }
    /// <summary>非空 = 已登记但有问题（指向旧路径 / 少参数 / 两种方式同时存在）。</summary>
    public string Problem { get; init; }

    public string MethodText => Method switch
    {
        AutoStartMethod.Task => "计划任务（登录后 20 秒启动，最高权限，不弹 UAC）",
        AutoStartMethod.RunKey => "注册表 Run（每次登录会弹一次 UAC 确认）",
        _ => "未开启"
    };
}

/// <summary>
/// 本程序自身的开机自启开关。统一从这里读写，托盘菜单和设置页都调它，避免两处各写一套。
/// 首选计划任务（RunLevel=HighestAvailable）：本程序清单要求管理员，用 Run 键每次登录都会弹 UAC，
/// 计划任务则直接以最高权限启动、登录时无提示；计划任务建不起来才退回 HKCU\Run。
/// </summary>
public static class AutoStart
{
    public const string TaskName = "PcCleaner_AutoStart";
    public const string RunValueName = "PcCleaner";
    public const string MinimizedArg = "--minimized";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string TaskNs = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    /// <summary>当前进程的 exe 路径（单文件发布时就是那个 exe，不会变成 dotnet.exe）。</summary>
    public static string CurrentExe
    {
        get
        {
            try
            {
                var p = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(p) && p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return p;
            }
            catch { }
            return Path.Combine(AppInfo.ExeDir, "PcCleaner.exe");
        }
    }

    /// <summary>登录时应当执行的命令：exe + --minimized（直接缩到托盘，不把主界面糊在脸上）。</summary>
    public static string ExpectedCommand => "\"" + CurrentExe + "\" " + MinimizedArg;

    // ---------------- 查询 ----------------

    public static AutoStartState Query()
    {
        var taskXml = QueryTaskXml();
        string runValue = ReadRunValue();

        if (taskXml != null || runValue != null)
        {
            var useTask = taskXml != null;
            string exe = null, args = null;
            if (useTask)
            {
                (exe, args) = ParseTaskAction(taskXml);
                // COM 读不到（极少数环境）但任务确实存在：当作已登记，只是拿不到目标
                if (exe == null) exe = "(计划任务存在，但读不到执行目标)";
            }
            else
            {
                (exe, args) = SplitCommand(runValue);
            }

            var problems = new List<string>();
            if (taskXml != null && runValue != null) problems.Add("计划任务与注册表同时登记，登录会启动两份");

            var target = (exe ?? "").Trim().Trim('"');
            if (target.Length > 0 && !target.StartsWith("(", StringComparison.Ordinal) && !SamePath(target, CurrentExe))
                problems.Add($"登记的目标是旧位置：{target}（当前程序在 {CurrentExe}）");
            if (useTask && (args ?? "").IndexOf(MinimizedArg, StringComparison.OrdinalIgnoreCase) < 0)
                problems.Add("计划任务没带 " + MinimizedArg + "，登录时会直接弹出主界面");

            return new AutoStartState
            {
                Enabled = true,
                Method = useTask ? AutoStartMethod.Task : AutoStartMethod.RunKey,
                RegisteredExe = exe,
                RegisteredArgs = args,
                Problem = problems.Count == 0 ? null : string.Join("；", problems)
            };
        }

        return new AutoStartState { Enabled = false, Method = AutoStartMethod.None };
    }

    public static bool IsEnabled() => Query().Enabled;

    /// <summary>给界面看的一句话说明（设置页、状态栏共用）。</summary>
    public static string Describe(AutoStartState st = null)
    {
        st ??= Query();
        if (!st.Enabled) return "当前未开启开机自动启动。";
        var s = "当前方式：" + st.MethodText;
        if (!string.IsNullOrWhiteSpace(st.RegisteredExe)) s += "　目标：" + st.RegisteredExe;
        if (!string.IsNullOrWhiteSpace(st.RegisteredArgs)) s += " " + st.RegisteredArgs;
        if (!string.IsNullOrWhiteSpace(st.Problem)) s += "　⚠ " + st.Problem;
        return s;
    }

    // ---------------- 开关 ----------------

    public static bool Enable(out string message)
    {
        // 先清掉另一种登记，避免登录时启动两份
        DeleteRunValue();
        DeleteTask();

        // 删不掉的旧计划任务（典型：当前不是管理员）就别再写 Run 键了，否则登录会启动两份
        if (QueryTaskXml() != null)
        {
            message = "检测到已有计划任务 " + TaskName + "，但当前权限删不掉/改不了它。" +
                      "\n请以管理员身份运行本程序后再设置（右键 exe →「以管理员身份运行」）。";
            Log.Warn("[自启] 旧计划任务删不掉，未写入 Run 键以免启动两份");
            return false;
        }

        var (ok, err) = CreateTask();
        if (ok)
        {
            message = "已开启开机自动启动：登录 Windows 后约 20 秒自动在托盘运行（计划任务方式，最高权限，不会弹 UAC）。";
            Log.Info("[自启] 已创建计划任务 " + TaskName + " → " + ExpectedCommand);
            return true;
        }

        var runErr = WriteRunValue();
        if (runErr == null)
        {
            message = "已开启开机自动启动（注册表 Run 方式）。\n\n注意：本程序需要管理员权限，这种写法每次登录都会弹一次 UAC 确认。" +
                      "\n想让登录时静默启动，请以管理员身份运行本程序后再勾选一次，会自动升级为计划任务方式。" +
                      "\n\n计划任务方式失败原因：" + err;
            Log.Warn("[自启] 计划任务创建失败，退回 Run 键：" + err);
            return true;
        }

        message = "开启开机自动启动失败。\n\n计划任务方式：" + err + "\n注册表方式：" + runErr;
        Log.Error("[自启] 开启失败：" + message);
        return false;
    }

    public static bool Disable(out string message)
    {
        var had = Query().Enabled;
        DeleteRunValue();
        DeleteTask();

        var still = Query();
        if (still.Enabled)
        {
            message = "关闭失败：登记仍然存在（" + still.MethodText + "）。可能需要以管理员身份运行本程序。";
            Log.Error("[自启] 关闭失败");
            return false;
        }

        message = had ? "已关闭开机自动启动，下次登录不会再自动运行。" : "开机自动启动本来就是关闭的。";
        Log.Info("[自启] " + message);
        return true;
    }

    // ---------------- 计划任务 ----------------

    private static (bool ok, string err) CreateTask()
    {
        string userId;
        try { userId = WindowsIdentity.GetCurrent().Name; }
        catch { userId = Environment.UserName; }

        var xml =
"<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
"<Task version=\"1.2\" xmlns=\"" + TaskNs + "\">\r\n" +
"  <RegistrationInfo>\r\n" +
"    <Description>登录后自动启动「电脑清理与 C 盘瘦身」，在托盘里继续做弹窗拦截与划词翻译。开关在本程序的「设置」页或托盘右键菜单。</Description>\r\n" +
"    <URI>\\" + TaskName + "</URI>\r\n" +
"  </RegistrationInfo>\r\n" +
"  <Triggers>\r\n" +
"    <LogonTrigger>\r\n" +
"      <Enabled>true</Enabled>\r\n" +
"      <UserId>" + XmlEsc(userId) + "</UserId>\r\n" +
"      <Delay>PT20S</Delay>\r\n" +
"    </LogonTrigger>\r\n" +
"  </Triggers>\r\n" +
"  <Principals>\r\n" +
"    <Principal id=\"Author\">\r\n" +
"      <UserId>" + XmlEsc(userId) + "</UserId>\r\n" +
"      <LogonType>InteractiveToken</LogonType>\r\n" +
"      <RunLevel>HighestAvailable</RunLevel>\r\n" +
"    </Principal>\r\n" +
"  </Principals>\r\n" +
"  <Settings>\r\n" +
"    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n" +
"    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
"    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
"    <AllowHardTerminate>true</AllowHardTerminate>\r\n" +
"    <StartWhenAvailable>false</StartWhenAvailable>\r\n" +
"    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\r\n" +
"    <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>\r\n" +
"    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n" +
"    <Enabled>true</Enabled>\r\n" +
"    <Hidden>false</Hidden>\r\n" +
"    <RunOnlyIfIdle>false</RunOnlyIfIdle>\r\n" +
"    <WakeToRun>false</WakeToRun>\r\n" +
"    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n" +
"    <Priority>7</Priority>\r\n" +
"  </Settings>\r\n" +
"  <Actions Context=\"Author\">\r\n" +
"    <Exec>\r\n" +
"      <Command>" + XmlEsc(CurrentExe) + "</Command>\r\n" +
"      <Arguments>" + MinimizedArg + "</Arguments>\r\n" +
"    </Exec>\r\n" +
"  </Actions>\r\n" +
"</Task>\r\n";

        var tmp = Path.Combine(Path.GetTempPath(), "PcCleaner_autostart_task.xml");
        try
        {
            // schtasks 读 XML 要 Unicode；顺手写 BOM，老系统更稳
            File.WriteAllText(tmp, xml, new UnicodeEncoding(false, true));

            var (code, err) = RunSchtasks("/Create /TN \"" + TaskName + "\" /XML \"" + tmp + "\" /F");
            if (code != 0) return (false, "schtasks 返回 " + code + (string.IsNullOrEmpty(err) ? "" : "（" + err + "）"));

            // 建完真读一遍，确认目标就是当前 exe（别出现“建成功但指向别处”）
            var check = QueryTaskXml();
            if (check == null) return (false, "任务建完读不回来（可能被策略拦了）");
            var (cmd, _) = ParseTaskAction(check);
            if (cmd != null && !SamePath(cmd.Trim('"'), CurrentExe))
                return (false, "任务目标不是当前程序：" + cmd);

            return (true, null);
        }
        catch (Exception ex) { return (false, ex.Message); }
        finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
    }

    private static void DeleteTask()
    {
        try
        {
            var t = Type.GetTypeFromProgID("Schedule.Service");
            if (t != null)
            {
                object svc = null;
                try
                {
                    svc = Activator.CreateInstance(t);
                    dynamic d = svc;
                    d.Connect();
                    d.GetFolder("\\").DeleteTask(TaskName, 0);
                }
                catch { }
                finally { try { if (svc != null) Marshal.ReleaseComObject(svc); } catch { } }
            }
        }
        catch { }

        // COM 不可用或删不掉时再用 schtasks 兜一次（任务不存在会返回非 0，这里不管）
        try { RunSchtasks("/Delete /TN \"" + TaskName + "\" /F"); } catch { }
    }

    private static string QueryTaskXml()
    {
        try
        {
            var t = Type.GetTypeFromProgID("Schedule.Service");
            if (t == null) return null;
            object svc = null;
            try
            {
                svc = Activator.CreateInstance(t);
                dynamic d = svc;
                d.Connect();
                dynamic task = d.GetFolder("\\").GetTask(TaskName);
                var xml = (string)task.Xml;
                return string.IsNullOrWhiteSpace(xml) ? null : xml;
            }
            catch { return null; }
            finally { try { if (svc != null) Marshal.ReleaseComObject(svc); } catch { } }
        }
        catch { return null; }
    }

    private static (string cmd, string args) ParseTaskAction(string xml)
    {
        try
        {
            var doc = XDocument.Parse(xml);
            XNamespace ns = TaskNs;
            var exec = doc.Descendants(ns + "Exec").FirstOrDefault() ?? doc.Descendants("Exec").FirstOrDefault();
            if (exec == null) return (null, null);
            var cmd = (exec.Element(ns + "Command") ?? exec.Element("Command"))?.Value?.Trim();
            var arg = (exec.Element(ns + "Arguments") ?? exec.Element("Arguments"))?.Value?.Trim();
            return (cmd, arg);
        }
        catch { return (null, null); }
    }

    private static (int code, string err) RunSchtasks(string args)
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p == null) return (-1, "无法启动 schtasks");
            var err = p.StandardError.ReadToEnd();
            p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(15000))
            {
                try { p.Kill(true); } catch { }
                return (-2, "schtasks 超时");
            }
            // 中文系统的报错是 GBK，这里只取 ASCII 能认出来的部分，避免乱码进日志
            return (p.ExitCode, Ascii(err));
        }
        catch (Exception ex) { return (-1, ex.Message); }
    }

    private static string Ascii(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder();
        foreach (var ch in s)
        {
            if (ch == '\r' || ch == '\n') { if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' '); continue; }
            sb.Append(ch < 128 ? ch : ' ');
        }
        var text = sb.ToString();
        while (text.Contains("  ")) text = text.Replace("  ", " ");
        return text.Trim();
    }

    // ---------------- 注册表 Run ----------------

    private static string ReadRunValue()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
            return k?.GetValue(RunValueName) as string;
        }
        catch { return null; }
    }

    private static string WriteRunValue()
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKeyPath, true);
            if (k == null) return "打不开 HKCU\\" + RunKeyPath;
            k.SetValue(RunValueName, ExpectedCommand, RegistryValueKind.String);
            return null;
        }
        catch (Exception ex) { return ex.Message; }
    }

    private static void DeleteRunValue()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKeyPath, true);
            if (k?.GetValue(RunValueName) != null) k.DeleteValue(RunValueName, false);
        }
        catch (Exception ex) { Log.Warn("[自启] 删除 Run 键失败：" + ex.Message); }
    }

    // ---------------- 小工具 ----------------

    public static string XmlEsc(string s) =>
        (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    private static bool SamePath(string a, string b)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
            return string.Equals(Path.GetFullPath(a.Trim().Trim('"')), Path.GetFullPath(b.Trim().Trim('"')),
                StringComparison.OrdinalIgnoreCase);
        }
        catch { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
    }

    /// <summary>把 "\"exe\" args" 或 "exe args" 拆成 exe 与参数。</summary>
    public static (string exe, string args) SplitCommand(string cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return (null, null);
        cmd = cmd.Trim();
        if (cmd[0] == '"')
        {
            var end = cmd.IndexOf('"', 1);
            if (end < 0) return (cmd.Trim('"'), "");
            return (cmd.Substring(1, end - 1), cmd.Substring(end + 1).Trim());
        }

        // 没引号：到第一个 ".exe" 为止（路径可能带空格，所以不用空格切）
        var idx = cmd.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            var cut = idx + 4;
            return (cmd.Substring(0, cut), cmd.Substring(cut).Trim());
        }
        var sp = cmd.IndexOf(' ');
        if (sp < 0) return (cmd, "");
        return (cmd.Substring(0, sp), cmd.Substring(sp + 1).Trim());
    }
}
