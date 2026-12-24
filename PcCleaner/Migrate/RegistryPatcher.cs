using System.Text;
using Microsoft.Win32;
using PcCleaner.Core;

namespace PcCleaner.Migrate;

/// <summary>一次注册表路径改写的结果：替换了几处、具体改了哪些值（用于日志与界面提示）。</summary>
public sealed class PatchResult
{
    public int Changes { get; set; }
    public List<string> Details { get; } = new();

    public void Add(string line)
    {
        if (Details.Count < 12) Details.Add(line);
    }
}

/// <summary>
/// 高级模式用：备份 / 替换注册表里指向旧安装路径的值。
/// 只处理软件自身的 Uninstall 注册项及其一级子键，属于实验性功能，操作前必须备份。
///
/// 注意：真实卸载键里的路径几乎都不是"裸路径"——
/// DisplayIcon 常是 "C:\...\app.exe",0，UninstallString 常是 "C:\...\uninst.exe" /S
/// 或带 "--installPath C:\..." 参数。v1.4.6 以前只认"完全等于旧路径"或"旧路径\…"，
/// 带引号/带参数的值全都匹配不到，结果只改了一半、甚至一处没改（静默返回 0），
/// 所以这里改成"边界感知"的字符串替换。
/// </summary>
public static class RegistryPatcher
{
    public static string BackupKey(string keyPath)
    {
        try
        {
            var dir = Path.Combine(AppConfig.Dir, "regbackup");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "app_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".reg");

            var psi = new System.Diagnostics.ProcessStartInfo("reg.exe", $"export \"{keyPath}\" \"{file}\" /y")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = System.Diagnostics.Process.Start(psi);
            p.WaitForExit(15000);
            if (File.Exists(file) && new FileInfo(file).Length > 0)
            {
                Log.Info("[注册表] 已备份 " + keyPath + " -> " + file);
                return file;
            }
            Log.Warn("[注册表] 备份失败：" + keyPath);
            return null;
        }
        catch (Exception ex)
        {
            Log.Error("[注册表] 备份异常", ex);
            return null;
        }
    }

    public static PatchResult ReplacePathInKey(string keyPath, string oldPath, string newPath)
    {
        var result = new PatchResult();
        try
        {
            using var key = OpenKey(keyPath, true);
            if (key == null)
            {
                Log.Warn("[注册表] 打不开键（可能已卸载或权限不足）：" + keyPath);
                return result;
            }

            ReplaceInKey(key, keyPath, oldPath, newPath, result);

            foreach (var sub in key.GetSubKeyNames())
            {
                try
                {
                    using var sk = key.OpenSubKey(sub, true);
                    if (sk != null) ReplaceInKey(sk, keyPath + "\\" + sub, oldPath, newPath, result);
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            Log.Error("[注册表] 替换路径异常", ex);
        }

        foreach (var d in result.Details) Log.Info("[注册表] " + d);
        Log.Info($"[注册表] {keyPath} 共替换 {result.Changes} 处（旧路径 {oldPath}）");
        return result;
    }

    private static void ReplaceInKey(RegistryKey key, string keyPath, string oldPath, string newPath, PatchResult result)
    {
        foreach (var name in key.GetValueNames())
        {
            try
            {
                if (key.GetValue(name) is not string value || value.Length == 0) continue;
                var replaced = ReplaceInValue(value, oldPath, newPath, out bool changed);
                if (!changed) continue;

                key.SetValue(name, replaced, key.GetValueKind(name));
                result.Changes++;
                result.Add($"{keyPath} → {name}：{Trim(value)} ⇒ {Trim(replaced)}");
            }
            catch (Exception ex)
            {
                Log.Warn($"[注册表] 改写值失败 {keyPath} → {name}：{ex.Message}");
            }
        }
    }

    /// <summary>
    /// 把字符串里"作为完整路径出现"的 oldPath 换成 newPath，保留引号、参数、",0" 等前后缀。
    /// 边界规则：前面必须是开头或 " ' = ; ( 空格；后面必须是结尾或 \ " ' , ; ) 空格。
    /// 这样 `C:\Program Files\App` 不会误伤 `C:\Program Files\Application`。
    /// </summary>
    public static string ReplaceInValue(string value, string oldPath, string newPath, out bool changed)
    {
        changed = false;
        if (string.IsNullOrEmpty(value) || string.IsNullOrEmpty(oldPath) || newPath == null) return value;
        if (value.IndexOf(oldPath, StringComparison.OrdinalIgnoreCase) < 0) return value;

        var sb = new StringBuilder(value.Length + 32);
        int i = 0;
        while (i < value.Length)
        {
            int hit = value.IndexOf(oldPath, i, StringComparison.OrdinalIgnoreCase);
            if (hit < 0)
            {
                sb.Append(value, i, value.Length - i);
                break;
            }

            bool okBefore = hit == 0 || IsBoundaryBefore(value[hit - 1]);
            int after = hit + oldPath.Length;
            bool okAfter = after >= value.Length || IsBoundaryAfter(value[after]);

            if (okBefore && okAfter)
            {
                sb.Append(value, i, hit - i);
                sb.Append(newPath);
                changed = true;
                i = after;
            }
            else
            {
                sb.Append(value, i, hit - i + 1);
                i = hit + 1;
            }
        }
        return sb.ToString();
    }

    private static bool IsBoundaryBefore(char c)
        => c == '"' || c == '\'' || c == '=' || c == ';' || c == '(' || c == ' ' || c == '\t';

    private static bool IsBoundaryAfter(char c)
        => c == '"' || c == '\'' || c == ',' || c == ';' || c == ')' || c == ' ' || c == '\t' || c == '\\';

    private static string Trim(string s) => s.Length <= 90 ? s : s.Substring(0, 87) + "…";

    public static bool Restore(string backupFile)
    {
        try
        {
            if (!File.Exists(backupFile)) return false;
            var psi = new System.Diagnostics.ProcessStartInfo("reg.exe", $"import \"{backupFile}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = System.Diagnostics.Process.Start(psi);
            p.WaitForExit(15000);
            Log.Info("[注册表] 已恢复备份：" + backupFile);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("[注册表] 恢复失败", ex);
            return false;
        }
    }

    /// <summary>Uninstall 键的路径里显式带了 WOW6432Node，所以固定按 64 位视图打开才不会错位。</summary>
    private static RegistryKey OpenKey(string keyPath, bool writable)
    {
        if (string.IsNullOrWhiteSpace(keyPath)) return null;
        var idx = keyPath.IndexOf('\\');
        var hiveName = (idx > 0 ? keyPath.Substring(0, idx) : keyPath).ToUpperInvariant();
        var sub = idx > 0 ? keyPath.Substring(idx + 1) : string.Empty;

        var hive = hiveName switch
        {
            "HKLM" => RegistryHive.LocalMachine,
            "HKCU" => RegistryHive.CurrentUser,
            "HKCR" => RegistryHive.ClassesRoot,
            "HKU" => RegistryHive.Users,
            _ => throw new ArgumentException("不支持的注册表根键：" + hiveName)
        };

        using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        return baseKey.OpenSubKey(sub, writable);
    }
}
