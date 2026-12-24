using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using PcCleaner.Core;

namespace PcCleaner.Migrate;

public sealed record LockedProcess(string Name, int Pid, string Kind);

/// <summary>
/// 检测某个目录/文件当前是否被运行中的程序占用。
/// 两条路：① 进程的可执行文件就在该目录里（该软件正在跑）；② Restart Manager 询问哪些进程持有该目录内文件的句柄。
/// 只读操作，不会结束任何进程。
/// </summary>
public static class ProcessLockProbe
{
    private const int ERROR_MORE_DATA = 234;
    private const int ERROR_SUCCESS = 0;

    /// <summary>探测目录或单文件。结果为空表示暂未发现占用（不代表绝对安全：服务、驱动、计划任务可能不在列表里）。</summary>
    public static List<LockedProcess> Probe(string path, int maxFiles = 48)
    {
        var found = new List<LockedProcess>();
        if (string.IsNullOrWhiteSpace(path)) return found;

        try
        {
            if (Directory.Exists(path))
            {
                ProbeRunningFrom(path, found);
                var samples = SampleFiles(path, maxFiles);
                if (samples.Count > 0) ProbeHolders(samples, found);
            }
            else if (File.Exists(path))
            {
                ProbeHolders(new List<string> { path }, found);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("[占用检测] 失败：" + ex.Message);
        }

        return found
            .GroupBy(p => p.Pid)
            .Select(g => g.First())
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>可执行文件落在该目录里的进程（绿色软件正在运行的最直接证据）。</summary>
    private static void ProbeRunningFrom(string folder, List<LockedProcess> found)
    {
        Process[] all;
        try { all = Process.GetProcesses(); } catch { return; }

        foreach (var p in all)
        {
            try
            {
                var exe = p.MainModule?.FileName;
                if (!string.IsNullOrEmpty(exe) && PathUtil.IsUnder(exe, folder))
                    Add(found, p.ProcessName + ".exe", p.Id, "程序正从该目录运行");
            }
            catch { /* 受保护/已退出的进程读不到路径，忽略 */ }
            finally { p.Dispose(); }
        }
    }

    /// <summary>
    /// 挑样本文件交给 Restart Manager。
    /// 关键是按体积优先：真正被程序独占的通常是磁盘镜像、数据库、虚拟内存这类大文件，
    /// 随机取几十个小文件很容易漏掉（例如模拟器的 userdata-qemu.img 被 qemu 独占）。
    /// </summary>
    private static List<string> SampleFiles(string folder, int max = 64)
    {
        var picked = new List<string>();
        var candidates = new List<(string Path, long Length)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            if (!seen.Add(path)) return;
            if (picked.Count < 16) { picked.Add(path); return; }
            try { candidates.Add((path, new FileInfo(path).Length)); } catch { }
        }

        // 1) 顶层 exe/dll 优先（绿色软件正在运行的最直接证据）
        try
        {
            var top = Directory.GetFiles(folder);
            foreach (var f in top.Where(f => f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                                             f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))) Add(f);
            foreach (var f in top) { if (picked.Count >= 16) break; Add(f); }
        }
        catch { }

        // 2) 再按体积取大文件（枚举有上限，避免超大目录把迁移卡在探测上）
        try
        {
            int scanned = 0;
            foreach (var f in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                if (++scanned > 20000) break;
                Add(f);
            }
        }
        catch { }

        foreach (var c in candidates.OrderByDescending(c => c.Length).Take(max - picked.Count))
            picked.Add(c.Path);

        return picked;
    }

    private static void ProbeHolders(List<string> files, List<LockedProcess> found)
    {
        uint session;
        var key = Guid.NewGuid().ToString("N");
        var rc = RmStartSession(out session, 0, key);
        if (rc != ERROR_SUCCESS)
        {
            Log.Warn($"[占用检测] RmStartSession 失败，错误码 {rc}");
            return;
        }

        try
        {
            rc = RmRegisterResources(session, (uint)files.Count, files.ToArray(), 0, null, 0, null);
            if (rc != ERROR_SUCCESS)
            {
                Log.Warn($"[占用检测] RmRegisterResources 失败，错误码 {rc}");
                return;
            }

            uint needed = 0, count = 0;
            rc = RmGetList(session, out needed, ref count, null, out _);
            if (rc == ERROR_SUCCESS) return;               // 没有人占用
            if (rc != ERROR_MORE_DATA || needed == 0) return;

            count = needed;
            var infos = new RM_PROCESS_INFO[needed];
            rc = RmGetList(session, out needed, ref count, infos, out _);
            if (rc != ERROR_SUCCESS && rc != ERROR_MORE_DATA) return;

            for (int i = 0; i < count && i < infos.Length; i++)
            {
                var info = infos[i];
                var name = string.IsNullOrWhiteSpace(info.strAppName)
                    ? ("PID " + info.Process.dwProcessId)
                    : info.strAppName;
                if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name += ".exe";
                Add(found, name, info.Process.dwProcessId, KindText(info.ApplicationType));
            }
        }
        finally
        {
            RmEndSession(session);
        }
    }

    private static string KindText(int type) => type switch
    {
        1 => "窗口程序正在使用",
        2 => "后台程序正在使用",
        3 => "服务正在使用",
        4 => "资源管理器正在使用",
        5 => "控制台程序正在使用",
        _ => "正在使用该目录内的文件"
    };

    private static void Add(List<LockedProcess> list, string name, int pid, string kind)
    {
        if (list.Any(p => p.Pid == pid && p.Name == name)) return;
        list.Add(new LockedProcess(name, pid, kind));
    }

    // ---------------- Restart Manager ----------------

    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public int dwProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string strAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string strServiceShortName;
        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, string strSessionKey);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint pSessionHandle);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint pSessionHandle, uint nFiles, string[] rgsFilenames,
        uint nApplications, RM_UNIQUE_PROCESS[] rgApplications, uint nServices, string[] rgsServiceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint dwSessionHandle, out uint pnProcInfoNeeded, ref uint pnProcInfo,
        [In, Out] RM_PROCESS_INFO[] rgAffectedApps, out uint lpdwRebootReasons);
}
