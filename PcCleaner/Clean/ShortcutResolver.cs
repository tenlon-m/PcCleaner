using PcCleaner.Core;

namespace PcCleaner.Clean;

/// <summary>快捷方式（.lnk）解析：给失效启动项检测和启动项功能说明共用。</summary>
public static class ShortcutResolver
{
    /// <summary>
    /// 解析 .lnk 的目标程序与参数（走 WScript.Shell 的 IShellLink）；解析失败返回 false。
    /// </summary>
    public static bool TryResolve(string lnk, out string target, out string args)
    {
        target = args = "";
        try
        {
            var t = Type.GetTypeFromProgID("WScript.Shell");
            if (t == null) return false;
            dynamic shell = Activator.CreateInstance(t);
            dynamic sc = shell.CreateShortcut(lnk);
            target = (string)(sc.TargetPath ?? "");
            args = (string)(sc.Arguments ?? "");
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"[快捷方式] 解析失败 {lnk}：{ex.Message}");
            return false;
        }
    }
}
