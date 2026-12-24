using System.Runtime.InteropServices;
using PcCleaner.Core;

namespace PcCleaner.Migrate;

/// <summary>
/// NTFS 目录联结（Junction）操作。用原生 DeviceIoControl 实现，
/// 不走 cmd mklink，避免中文路径在命令行里被转码破坏。
/// </summary>
public static class Junction
{
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint FILE_SHARE_DELETE = 0x00000004;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
    private const uint FSCTL_SET_REPARSE_POINT = 0x000900A4;
    private const uint IO_REPARSE_TAG_MOUNT_POINT = 0xA0000003;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(IntPtr hDevice, uint dwIoControlCode, byte[] lpInBuffer,
        int nInBufferSize, IntPtr lpOutBuffer, int nOutBufferSize, out int lpBytesReturned, IntPtr lpOverlapped);

    public static bool IsJunction(string path) => PathUtil.IsReparsePoint(path);

    public static string GetTarget(string path)
    {
        try
        {
            var di = new DirectoryInfo(path);
            if (!di.Exists) return null;
            var direct = di.LinkTarget;
            if (!string.IsNullOrEmpty(direct))
            {
                try
                {
                    if (!Path.IsPathRooted(direct))
                        direct = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, direct));
                }
                catch { }
                return direct;
            }
            var resolved = di.ResolveLinkTarget(true);
            return resolved?.FullName;
        }
        catch { return null; }
    }

    /// <summary>创建目录联结：linkPath 必须不存在（或为空目录），targetPath 必须已存在。</summary>
    public static bool Create(string linkPath, string targetPath)
    {
        try
        {
            if (!Directory.Exists(targetPath))
            {
                Log.Warn($"[联结] 目标目录不存在：{targetPath}");
                return false;
            }
            if (Directory.Exists(linkPath) && !IsJunction(linkPath))
            {
                if (Directory.GetFileSystemEntries(linkPath).Length > 0)
                {
                    Log.Warn($"[联结] 链接位置已有非空目录，无法创建：{linkPath}");
                    return false;
                }
                Directory.Delete(linkPath, false);
            }
            if (Directory.Exists(linkPath) && IsJunction(linkPath))
            {
                Directory.Delete(linkPath, false);
            }

            Directory.CreateDirectory(linkPath);

            var substitute = @"\??\" + targetPath;
            var print = targetPath;
            var subBytes = System.Text.Encoding.Unicode.GetBytes(substitute);
            var printBytes = System.Text.Encoding.Unicode.GetBytes(print);

            int pathLen = subBytes.Length + 2 + printBytes.Length + 2;
            int dataLen = 8 + pathLen;
            int totalLen = 8 + dataLen;
            var buffer = new byte[totalLen];

            BitConverter.GetBytes(IO_REPARSE_TAG_MOUNT_POINT).CopyTo(buffer, 0);
            BitConverter.GetBytes((ushort)dataLen).CopyTo(buffer, 4);
            BitConverter.GetBytes((ushort)0).CopyTo(buffer, 6);
            BitConverter.GetBytes((ushort)0).CopyTo(buffer, 8);                          // SubstituteNameOffset
            BitConverter.GetBytes((ushort)subBytes.Length).CopyTo(buffer, 10);            // SubstituteNameLength
            BitConverter.GetBytes((ushort)(subBytes.Length + 2)).CopyTo(buffer, 12);      // PrintNameOffset
            BitConverter.GetBytes((ushort)printBytes.Length).CopyTo(buffer, 14);          // PrintNameLength

            subBytes.CopyTo(buffer, 16);
            printBytes.CopyTo(buffer, 16 + subBytes.Length + 2);

            var handle = CreateFileW(linkPath, GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, IntPtr.Zero,
                OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero);
            if (handle == IntPtr.Zero || handle.ToInt64() == -1)
            {
                Log.Warn($"[联结] 打开目录句柄失败，错误码 {Marshal.GetLastWin32Error()}");
                return false;
            }

            try
            {
                bool ok = DeviceIoControl(handle, FSCTL_SET_REPARSE_POINT, buffer, totalLen,
                    IntPtr.Zero, 0, out _, IntPtr.Zero);
                if (!ok)
                {
                    Log.Warn($"[联结] 设置联结失败，错误码 {Marshal.GetLastWin32Error()}");
                    return false;
                }
            }
            finally
            {
                CloseHandle(handle);
            }

            if (IsJunction(linkPath))
            {
                Log.Info($"[联结] 已创建 {linkPath} -> {targetPath}");
                return true;
            }
            return false;
        }
        catch (Exception ex)
        {
            Log.Error("[联结] 创建异常", ex);
            return false;
        }
    }

    /// <summary>删除联结本身（不会删除目标目录内容）。</summary>
    public static bool Delete(string linkPath) => TryDelete(linkPath, out _);

    /// <summary>删除联结并给出人话原因。系统内置的兼容性联结一律拒绝删除。</summary>
    public static bool TryDelete(string linkPath, out string error)
    {
        error = null;
        try
        {
            if (!LinkGuard.CanDelete(linkPath, out var reason))
            {
                error = reason;
                Log.Warn($"[联结] 拒绝删除系统内置联结：{linkPath}");
                return false;
            }
            if (!Directory.Exists(linkPath)) return true;
            if (!IsJunction(linkPath))
            {
                error = "该路径不是目录联结，已拒绝删除。";
                Log.Warn($"[联结] 目标不是联结，拒绝删除：{linkPath}");
                return false;
            }
            Directory.Delete(linkPath, false);
            if (Directory.Exists(linkPath))
            {
                error = "删除后目录仍然存在，可能被其他程序占用。";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Log.Error("[联结] 删除异常", ex);
            return false;
        }
    }
}
