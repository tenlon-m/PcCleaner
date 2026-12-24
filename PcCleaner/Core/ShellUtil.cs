using System.Diagnostics;

namespace PcCleaner.Core;

/// <summary>调用资源管理器打开目录 / 定位文件，以及执行命令行程序并回收输出。</summary>
public static class ShellUtil
{
    public static void OpenFolder(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return;

            if (Directory.Exists(path))
            {
                Start("explorer.exe", "\"" + path + "\"");
                return;
            }

            if (File.Exists(path))
            {
                Start("explorer.exe", "/select,\"" + path + "\"");
                return;
            }

            // 目标不存在时退到最近的已存在父目录
            var dir = path;
            for (int i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
            {
                dir = Path.GetDirectoryName(dir);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    Start("explorer.exe", "\"" + dir + "\"");
                    return;
                }
            }
        }
        catch (Exception ex) { Log.Warn("打开目录失败：" + ex.Message); }
    }

    public static void OpenRecycleBin()
    {
        try { Start("explorer.exe", "shell:RecycleBinFolder"); }
        catch (Exception ex) { Log.Warn("打开回收站失败：" + ex.Message); }
    }

    public static void OpenUrl(string url)
    {
        try { Start(url, ""); }
        catch (Exception ex) { Log.Warn("打开链接失败：" + ex.Message); }
    }

    public static void Start(string file, string args)
    {
        var psi = new ProcessStartInfo(file, args) { UseShellExecute = true };
        Process.Start(psi);
    }

    /// <summary>执行命令行工具，返回合并输出。统一用 UTF-8 输出，避免中文乱码。</summary>
    public static async Task<(int code, string output)> RunAsync(string fileName, string arguments, int timeoutMs = 60000)
    {
        var psi = new ProcessStartInfo(fileName, arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };

        using var p = new Process { StartInfo = psi };
        var sb = new System.Text.StringBuilder();
        p.OutputDataReceived += (s, e) => { if (e.Data != null) sb.AppendLine(e.Data); };
        p.ErrorDataReceived += (s, e) => { if (e.Data != null) sb.AppendLine(e.Data); };

        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();

        var finished = await Task.Run(() => p.WaitForExit(timeoutMs));
        if (!finished)
        {
            try { p.Kill(true); } catch { }
            return (-1, sb + "\n（超时未结束，已终止）");
        }
        return (p.ExitCode, sb.ToString());
    }

    /// <summary>执行 cmd 命令，先把控制台切到 UTF-8（chcp 65001）再执行，中文输出不乱码。</summary>
    public static Task<(int code, string output)> RunCmdAsync(string command, int timeoutMs = 60000)
        => RunAsync("cmd.exe", "/c chcp 65001>nul & " + command, timeoutMs);
}
