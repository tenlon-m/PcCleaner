using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace PcCleaner.Core;

/// <summary>占用某个文件/文件夹的进程（来自 Restart Manager，系统官方口径）。</summary>
public sealed class LockerInfo
{
    public int Pid { get; init; }
    public string ProcessName { get; init; } = string.Empty;
    public string ExePath { get; init; } = string.Empty;
    public string AppName { get; init; } = string.Empty;
    public string ServiceName { get; init; } = string.Empty;
    public string AppTypeText { get; init; } = string.Empty;
    public bool Restartable { get; init; }
    /// <summary>不为空表示禁止结束，文字是原因。</summary>
    public string BlockReason { get; init; }
    public bool CanKill => string.IsNullOrEmpty(BlockReason);

    public string Describe => $"{ProcessName}（PID {Pid}）{AppTypeText}" +
        (string.IsNullOrEmpty(ServiceName) ? "" : " · 服务 " + ServiceName) +
        (CanKill ? "" : " · 禁止结束：" + BlockReason);
}

public sealed class LockerScan
{
    public string Target { get; init; } = string.Empty;
    public bool IsDirectory { get; init; }
    public bool Exists { get; init; }
    /// <summary>能否以独占方式打开（文件才有意义）；文件夹为 null。</summary>
    public bool? ExclusiveOpenOk { get; init; }
    /// <summary>文件夹专用：目录句柄此刻是否没人独占（null = 没查/查不出）。</summary>
    public bool? DirectoryHandleFree { get; set; }
    public int FilesChecked { get; set; }
    public List<LockerInfo> Lockers { get; } = new();
    public List<string> Problems { get; } = new();

    public bool Busy => Lockers.Count > 0 || ExclusiveOpenOk == false || DirectoryHandleFree == false;
}

/// <summary>
/// 用 Windows Restart Manager 查「谁占着这个文件」——系统自带、不需要管理员、口径与资源监视器一致。
/// 文件夹会检查它自身 + 其中的文件（有上限，避免超大目录把界面拖死）。
/// </summary>
public static class RestartManager
{
    private const int CchRmSessionKey = 32;
    private const int CchRmMaxAppName = 255;
    private const int CchRmMaxSvcName = 63;
    private const int ErrorMoreData = 234;
    private const int ErrorSuccess = 0;

    private const int CchRmMaxFilesPerCheck = 600;   // 文件夹检查时的文件上限

    /// <summary>
    /// RM_UNIQUE_PROCESS = DWORD + FILETIME（两个 DWORD，对齐 4，共 12 字节）。
    /// 千万别写成 int + long：long 对齐 8 会让这个结构体变成 16 字节，
    /// 后面 strAppName/strServiceShortName 整体错位 4 字节 —— 实测表现是进程名少了前两个字（"Windows PowerShell" 变 "ndows PowerShell"）。
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct RM_UNIQUE_PROCESS
    {
        public int dwProcessId;
        public uint StartLow;
        public uint StartHigh;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CchRmMaxAppName + 1)] public string strAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CchRmMaxSvcName + 1)] public string strServiceShortName;
        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, StringBuilder strSessionKey);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint pSessionHandle, uint nFiles, string[] rgsFilenames,
        uint nApplications, IntPtr rgApplications, uint nServices, string[] rgsServiceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint dwSessionHandle, out uint pnProcInfoNeeded, ref uint pnProcInfo,
        [In, Out] RM_PROCESS_INFO[] rgAffectedApps, out uint lpdwRebootReasons);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint pSessionHandle);

    // 绝不允许"解除占用"去结束这些进程：结束了会当场蓝屏/丢会话/让系统停止响应
    private static readonly HashSet<string> ProtectedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "system", "registry", "memory compression", "idle",
        "smss", "csrss", "wininit", "winlogon", "services", "lsass", "lsaiso", "svchost",
        "fontdrvhost", "dwm", "sihost", "shellexperiencehost", "startmenuexperiencehost",
        "trustedinstaller", "tiworker", "msmpeng", "securityhealthservice", "wudfhost",
        "audiodg", "logonui", "userinit", "spoolsv"
    };

    /// <summary>是否是禁止结束的进程（系统关键/本程序/自身）。</summary>
    public static string KillBlockReason(int pid, string processName)
    {
        if (pid <= 4) return "系统核心进程（PID " + pid + "）";
        if (pid == Environment.ProcessId) return "本程序自己";
        if (!string.IsNullOrEmpty(processName) && ProtectedProcesses.Contains(processName))
            return "系统关键进程，结束会导致蓝屏/掉会话";
        return null;
    }

    /// <summary>接入右键菜单的入口：路径 → 检查结果（不抛异常）。</summary>
    public static LockerScan Scan(string path)
    {
        var isDir = false;
        var exists = false;
        try { exists = Directory.Exists(path); isDir = exists; if (!exists) exists = File.Exists(path); } catch { }

        var scan = new LockerScan
        {
            Target = path ?? "",
            IsDirectory = isDir,
            Exists = exists,
            ExclusiveOpenOk = exists && !isDir ? CanOpenExclusive(path) : null
        };

        if (!exists)
        {
            scan.Problems.Add("目标不存在（可能已被移动或删除）。");
            return scan;
        }

        var files = new List<string>();
        if (isDir)
        {
            // 注意：不能把目录路径本身登记给 Restart Manager —— RmRegisterResources 只接受文件，
            // 传目录会直接返回 ERROR_ACCESS_DENIED(5)，整个查询就废了。
            // 目录句柄是否被独占，另用 CreateFile(share=0) 探一次。
            scan.DirectoryHandleFree = CanOpenDirectoryExclusive(path);

            int added = 0, walked = 0;
            var budget = Stopwatch.StartNew();
            try
            {
                foreach (var f in PathUtil.SafeEnumerateFiles(path, CancellationToken.None))
                {
                    walked++;
                    files.Add(f);
                    if (++added >= CchRmMaxFilesPerCheck) break;
                    if ((walked & 0x3F) == 0 && budget.ElapsedMilliseconds > 4000) break;   // 超大目录别把界面拖死
                }
            }
            catch (Exception ex) { scan.Problems.Add("枚举目录内容时出错：" + ex.Message); }
            if (added >= CchRmMaxFilesPerCheck || budget.ElapsedMilliseconds > 4000)
                scan.Problems.Add($"目录内容很多，只检查了 {added} 个文件（约 4 秒），够定位常见的占用进程。");
            if (scan.DirectoryHandleFree == false)
                scan.Problems.Add("文件夹本身被某个程序以「不共享」方式打开了，Restart Manager 只能查文件、查不到目录句柄的持有者；" +
                                  "请先关掉正在浏览或使用这个文件夹的程序（资源管理器窗口、压缩软件、同步盘等）。");
        }
        else
        {
            files.Add(path);
        }

        scan.FilesChecked = files.Count;
        if (files.Count > 0)
        {
            if (!TryFindLockers(files, out var lockers, out var err))
                scan.Problems.Add(err);
            else
                scan.Lockers.AddRange(lockers);
        }
        return scan;
    }

    private const uint FileListDirectory = 0x0001;
    private const uint FileReadAttributes = 0x0080;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const int ErrorSharingViolation = 32;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string lpFileName,
        uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    /// <summary>
    /// 目录句柄是否没人独占：以「不共享」方式打开目录（FILE_FLAG_BACKUP_SEMANTICS）。
    /// 返回 true 表示能独占打开（没人占），false 表示共享冲突（有程序占着），null 表示权限/其它原因查不出。
    /// </summary>
    public static bool? CanOpenDirectoryExclusive(string dir)
    {
        try
        {
            using var h = CreateFileW(dir, FileListDirectory | FileReadAttributes, 0, IntPtr.Zero,
                OpenExisting, FileFlagBackupSemantics, IntPtr.Zero);
            if (h != null && !h.IsInvalid) return true;
            var err = Marshal.GetLastWin32Error();
            if (err == ErrorSharingViolation) return false;
            return null;
        }
        catch { return null; }
    }

    /// <summary>用 Restart Manager 找出占用这些文件的进程；失败返回 false 并给出原因。</summary>
    public static bool TryFindLockers(IReadOnlyList<string> files, out List<LockerInfo> lockers, out string error)
    {
        lockers = new List<LockerInfo>();
        error = null;
        if (files == null || files.Count == 0) return true;

        var key = new StringBuilder(CchRmSessionKey + 1);
        var rc = RmStartSession(out var session, 0, key);
        if (rc != ErrorSuccess)
        {
            error = "无法开启 Restart Manager 会话（错误 " + rc + "）";
            return false;
        }

        try
        {
            rc = RmRegisterResources(session, (uint)files.Count, files.ToArray(), 0, IntPtr.Zero, 0, null);
            if (rc != ErrorSuccess)
            {
                error = rc == 5
                    ? "登记目标失败：Restart Manager 不接受这个路径（目录不能登记，权限不足也会报 5）"
                    : "登记目标失败（错误 " + rc + "）";
                return false;
            }

            uint needed = 0, count = 0, reasons = 0;
            var buffer = new RM_PROCESS_INFO[8];
            rc = RmGetList(session, out needed, ref count, buffer, out reasons);
            if (rc == ErrorMoreData)
            {
                count = needed;
                buffer = new RM_PROCESS_INFO[Math.Max(needed, 1)];
                rc = RmGetList(session, out needed, ref count, buffer, out reasons);
            }
            if (rc != ErrorSuccess && rc != ErrorMoreData)
            {
                error = "读取占用进程失败（错误 " + rc + "）";
                return false;
            }

            var seen = new HashSet<int>();
            for (int i = 0; i < count && i < buffer.Length; i++)
            {
                var info = buffer[i];
                var pid = info.Process.dwProcessId;
                if (pid <= 0 || !seen.Add(pid)) continue;
                var name = SafeName(pid);
                lockers.Add(new LockerInfo
                {
                    Pid = pid,
                    ProcessName = name,
                    ExePath = SafePath(pid),
                    AppName = info.strAppName ?? "",
                    ServiceName = info.strServiceShortName ?? "",
                    AppTypeText = AppType(info.ApplicationType),
                    Restartable = info.bRestartable,
                    BlockReason = KillBlockReason(pid, name)
                });
            }

            // 全是"已退出"的，等于没查到
            lockers.RemoveAll(l => l.ProcessName == "（已退出）");
            return true;
        }
        finally { RmEndSession(session); }
    }

    private static string AppType(int t) => t switch
    {
        1 => "有主窗口的程序",
        2 => "后台窗口程序",
        3 => "系统服务",
        4 => "资源管理器",
        5 => "控制台程序",
        6 => "系统关键进程",
        _ => "类型未知"
    };

    private static string SafeName(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return p.ProcessName; } catch { return "（已退出）"; }
    }

    private static string SafePath(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return p.MainModule?.FileName ?? ""; }
        catch { return ""; }
    }

    /// <summary>能不能以独占方式打开（判断"是否真的还被占着"，不修改内容）。</summary>
    public static bool CanOpenExclusive(string file)
    {
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (FileNotFoundException) { return true; }        // 已经没了也就不算占用
        catch (DirectoryNotFoundException) { return true; }
        catch (UnauthorizedAccessException) { return false; }  // 权限问题也算"打不开"
        catch (IOException) { return false; }                  // 被占用
        catch { return false; }
    }
}
