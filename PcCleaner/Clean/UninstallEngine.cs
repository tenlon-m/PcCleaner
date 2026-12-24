using System.Diagnostics;
using System.Text.RegularExpressions;
using PcCleaner.Core;

namespace PcCleaner.Clean;

/// <summary>
/// 调用软件自己的卸载程序（和「程序和功能」里点卸载是同一件事），
/// MSI 安装的直接拼 msiexec /x{GUID}，静默卸载优先用 QuietUninstallString。
/// </summary>
public static class UninstallEngine
{
    public sealed record Command(string ExeFile, string Arguments, bool IsMsi, string Display);

    /// <summary>把注册表里的卸载命令解析成「exe + 参数」，必要时换成 MSI 的 /x 形式。</summary>
    public static Command BuildCommand(InstalledProgram p, bool quiet)
    {
        var raw = (quiet && !string.IsNullOrWhiteSpace(p.QuietUninstallString))
            ? p.QuietUninstallString
            : p.UninstallString;

        if (string.IsNullOrWhiteSpace(raw)) return null;

        // MSI：注册表里常见 MSIEXEC.EXE /I{GUID} 或 MsiExec.exe /X{GUID}，统一改成 /x{GUID}
        if (raw.IndexOf("msiexec", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            var m = Regex.Match(raw, @"\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}");
            if (m.Success)
            {
                var args = "/x" + m.Value + (quiet ? " /qn /norestart" : "");
                return new Command("msiexec.exe", args, true, "msiexec.exe " + args);
            }
        }

        var (exe, rest) = SplitCommand(raw);
        if (string.IsNullOrWhiteSpace(exe)) return null;

        // 只写文件名（MsiExec.exe、unins000.exe 之类）时到 System32 找一下
        var resolved = exe;
        if (!exe.Contains('\\') && !exe.Contains('/'))
        {
            var sys = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), exe);
            if (File.Exists(sys)) resolved = sys;
        }

        if (quiet)
        {
            // 没有 QuietUninstallString 的普通安装包：尝试常见静默参数（很多 NSIS/Inno 都认）
            if (!rest.Contains("/S", StringComparison.OrdinalIgnoreCase) &&
                !rest.Contains("/silent", StringComparison.OrdinalIgnoreCase) &&
                !rest.Contains("/VERYSILENT", StringComparison.OrdinalIgnoreCase) &&
                !rest.Contains("/quiet", StringComparison.OrdinalIgnoreCase))
                rest = (rest + " /S").Trim();
        }

        return new Command(resolved, rest, false, (rest.Length > 0 ? $"\"{resolved}\" {rest}" : $"\"{resolved}\""));
    }

    /// <summary>拆 "C:\a b\x.exe" /param → (C:\a b\x.exe, /param)。</summary>
    public static (string exe, string args) SplitCommand(string raw)
    {
        var s = (raw ?? "").Trim();
        if (s.Length == 0) return ("", "");

        if (s.StartsWith("\""))
        {
            int end = s.IndexOf('"', 1);
            if (end > 1) return (s.Substring(1, end - 1), s.Substring(end + 1).Trim());
            return (s.Trim('"'), "");
        }

        int exeIdx = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIdx > 0)
        {
            var exe = s.Substring(0, exeIdx + 4).Trim();
            var args = s.Substring(exeIdx + 4).Trim();
            return (exe.Trim('"'), args);
        }

        int space = s.IndexOf(' ');
        return space > 0 ? (s.Substring(0, space), s.Substring(space + 1).Trim()) : (s, "");
    }

    /// <summary>启动卸载程序并等它退出。返回 (是否成功启动, 结果说明)。</summary>
    public static async Task<(bool ok, string message)> RunAsync(InstalledProgram p, bool quiet, CancellationToken ct)
    {
        var cmd = BuildCommand(p, quiet);
        if (cmd == null) return (false, "这条记录没有可用的卸载命令");
        if (cmd.ExeFile.Contains('\\') && !File.Exists(cmd.ExeFile))
            return (false, "卸载程序不存在：" + cmd.ExeFile);

        Log.Info($"[卸载] 启动：{cmd.Display}");

        var psi = new ProcessStartInfo(cmd.ExeFile, cmd.Arguments)
        {
            UseShellExecute = true,
            WorkingDirectory = SafeDir(cmd.ExeFile)
        };
        if (cmd.IsMsi) psi.UseShellExecute = false;   // msiexec 不需要 shell，也不需要再提权

        Process proc;
        try { proc = Process.Start(psi); }
        catch (Exception ex)
        {
            Log.Error("[卸载] 启动失败", ex);
            return (false, "启动卸载程序失败：" + ex.Message);
        }
        if (proc == null) return (false, "启动卸载程序失败（系统没有返回进程）");

        try
        {
            using (proc)
            {
                // 最多等 20 分钟；卸载向导可能要用户点几下，别自己先退出
                var wait = proc.WaitForExitAsync(ct);
                var done = await Task.WhenAny(wait, Task.Delay(TimeSpan.FromMinutes(20), ct)) == wait;
                if (!done) return (false, "等了 20 分钟卸载程序还没结束（可能停在了它自己的界面）。请到它的窗口里完成，再回来点「扫描残留」。");

                var code = proc.ExitCode;
                Log.Info($"[卸载] 退出码 {code}：{p.Name}");
                return code switch
                {
                    0 => (true, $"卸载程序已正常结束（退出码 0）"),
                    1605 => (true, "该软件已经不在系统里（MSI 1605），可以直接扫描残留"),
                    3010 => (true, "卸载完成，但需要重启系统才算彻底完成（退出码 3010）"),
                    1641 => (true, "卸载完成，卸载程序已自动重启（退出码 1641）"),
                    1223 => (false, "你在卸载向导里点了取消（退出码 1223）"),
                    _ => (false, $"卸载程序退出码 {code}（非 0；如果是它自己弹窗让你手动处理，按提示走完再点「扫描残留」）")
                };
            }
        }
        catch (OperationCanceledException) { return (false, "已取消等待（卸载程序可能还在跑）"); }
        catch (Exception ex)
        {
            Log.Error("[卸载] 等待进程失败", ex);
            return (false, "等待卸载程序失败：" + ex.Message);
        }
    }

    private static string SafeDir(string exe)
    {
        try
        {
            var dir = Path.GetDirectoryName(exe);
            return string.IsNullOrEmpty(dir) || !Directory.Exists(dir) ? Environment.SystemDirectory : dir;
        }
        catch { return Environment.SystemDirectory; }
    }
}
