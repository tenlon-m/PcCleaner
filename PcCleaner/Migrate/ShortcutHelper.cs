using PcCleaner.Core;

namespace PcCleaner.Migrate;

/// <summary>在原位置生成 .lnk 快捷方式（普通大文件迁移后使用）。</summary>
public static class ShortcutHelper
{
    public static bool Create(string lnkPath, string targetPath)
    {
        bool ok = false;
        var thread = new Thread(() =>
        {
            try
            {
                var type = Type.GetTypeFromProgID("WScript.Shell");
                if (type == null) return;
                dynamic shell = Activator.CreateInstance(type);
                if (shell == null) return;
                dynamic sc = shell.CreateShortcut(lnkPath);
                sc.TargetPath = targetPath;
                sc.WorkingDirectory = Path.GetDirectoryName(targetPath) ?? string.Empty;
                sc.Description = "原文件已迁移到 " + targetPath;
                sc.Save();
                ok = File.Exists(lnkPath);
            }
            catch (Exception ex)
            {
                Log.Warn("创建快捷方式失败：" + ex.Message);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join(8000);
        return ok;
    }
}
