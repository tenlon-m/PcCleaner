using Microsoft.Win32;
using System.Runtime.InteropServices;

namespace PcCleaner.Core;

/// <summary>
/// 「解除文件占用」右键菜单：只写 HKCU\Software\Classes（当前用户，不需要管理员），
/// 程序启动时登记、退出时撤销——所以菜单项只在程序运行时存在，不会永久改系统。
/// 菜单点击后由 --unlock 参数把路径交给本程序处理。
/// </summary>
public static class ShellMenu
{
    public const string VerbKey = "PcCleanerUnlock";
    public const string VerbText = "解除文件/文件夹占用（PcCleaner）";
    private const string RunArg = "--unlock";

    /// <summary>挂到哪些对象上：*（所有文件）、Directory（文件夹）、Directory\Background（文件夹空白处）。</summary>
    public static readonly string[] Scopes = { "*", @"Directory", @"Directory\Background" };

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

    private const int ShcneAssocChanged = 0x08000000;

    public static string CommandLine(string exePath) => $"\"{exePath}\" {RunArg} \"%1\"";
    public static string BackgroundCommandLine(string exePath) => $"\"{exePath}\" {RunArg} \"%V\"";

    private static RegistryKey ClassesRoot() =>
        Registry.CurrentUser.CreateSubKey(@"Software\Classes", RegistryKeyPermissionCheck.ReadWriteSubTree);

    /// <summary>登记（幂等）；成功返回 true，失败给出原因。</summary>
    public static bool Register(string exePath, out string error)
    {
        error = null;
        try
        {
            using var classes = ClassesRoot();
            foreach (var scope in Scopes)
            {
                var isBackground = scope.EndsWith(@"\Background", StringComparison.OrdinalIgnoreCase);
                using var verb = classes.CreateSubKey($@"{scope}\shell\{VerbKey}", true);
                verb.SetValue("", isBackground ? VerbText + "（当前文件夹）" : VerbText);
                verb.SetValue("Icon", exePath + ",0");
                verb.SetValue("MultiSelectModel", "Single");
                using var cmd = verb.CreateSubKey("command", true);
                cmd.SetValue("", isBackground ? BackgroundCommandLine(exePath) : CommandLine(exePath));
            }
            Notify();
            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            return false;
        }
    }

    /// <summary>撤销登记（幂等）；不碰别的程序的菜单。</summary>
    public static bool Unregister(out string error)
    {
        error = null;
        try
        {
            using var classes = ClassesRoot();
            foreach (var scope in Scopes)
            {
                try { classes.DeleteSubKeyTree($@"{scope}\shell\{VerbKey}", false); } catch { }
            }
            Notify();
            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            return false;
        }
    }

    /// <summary>当前是否登记着（判断菜单行是否存在）。</summary>
    public static bool IsRegistered()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey($@"Software\Classes\*\shell\{VerbKey}\command");
            return k?.GetValue("") != null;
        }
        catch { return false; }
    }

    /// <summary>读出登记的启动命令行（用来核对指向的是不是当前 exe）。</summary>
    public static string RegisteredCommand()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey($@"Software\Classes\*\shell\{VerbKey}\command");
            return k?.GetValue("") as string;
        }
        catch { return null; }
    }

    private static void Notify()
    {
        try { SHChangeNotify(ShcneAssocChanged, 0, IntPtr.Zero, IntPtr.Zero); } catch { }
    }
}
