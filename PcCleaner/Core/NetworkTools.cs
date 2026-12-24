using Microsoft.Win32;

namespace PcCleaner.Core;

/// <summary>网络修复：DNS、Winsock、TCP/IP、代理设置与连通性测试。全部调用系统自带命令，可随时查看输出。</summary>
public static class NetworkTools
{
    public static Task<(int code, string output)> FlushDns() => ShellUtil.RunCmdAsync("ipconfig /flushdns", 30000);

    public static Task<(int code, string output)> ResetWinsock() => ShellUtil.RunCmdAsync("netsh winsock reset", 60000);

    public static Task<(int code, string output)> ResetTcpIp() => ShellUtil.RunCmdAsync("netsh int ip reset", 90000);

    public static Task<(int code, string output)> RenewIp() => ShellUtil.RunCmdAsync("ipconfig /release & ipconfig /renew", 120000);

    public static Task<(int code, string output)> ShowConfig() => ShellUtil.RunCmdAsync("ipconfig /all", 30000);

    public static Task<(int code, string output)> PingGateway() => ShellUtil.RunCmdAsync("ping -n 4 223.5.5.5", 30000);

    public static Task<(int code, string output)> ResolveDns() => ShellUtil.RunCmdAsync("nslookup www.baidu.com", 30000);

    public static Task<(int code, string output)> RoutePrint() => ShellUtil.RunCmdAsync("route print -4", 30000);

    /// <summary>清掉系统代理设置（很多人上不了网是被残留代理劫持）。删前先把四个值导出成 .reg 备份。</summary>
    public static (bool ok, string message) ResetProxy()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Internet Settings", writable: true);
            if (key == null) return (false, "找不到 Internet 设置项");

            var backup = BackupProxy(key);
            var hadProxy = key.GetValue("ProxyEnable") != null || key.GetValue("ProxyServer") != null;
            key.DeleteValue("ProxyEnable", throwOnMissingValue: false);
            key.DeleteValue("ProxyServer", throwOnMissingValue: false);
            key.DeleteValue("ProxyOverride", throwOnMissingValue: false);
            key.DeleteValue("AutoConfigURL", throwOnMissingValue: false);

            Native.RefreshInternetSettings();
            var tail = backup == null ? "" : $"，原设置已备份到 {backup}（双击可还原）";
            return (true, hadProxy ? "已清除残留代理设置" + tail : "本来就没有设置代理，已确认清空");
        }
        catch (Exception ex) { return (false, "清除代理失败：" + ex.Message); }
    }

    /// <summary>把将被删除的四个值写成标准 .reg 文件，供用户随时还原。</summary>
    private static string BackupProxy(RegistryKey key)
    {
        try
        {
            var dir = Path.Combine(AppConfig.Dir, "regbackup");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, $"proxy_{DateTime.Now:yyyyMMdd_HHmmss}.reg");

            var sb = new System.Text.StringBuilder();
            sb.AppendLine("Windows Registry Editor Version 5.00");
            sb.AppendLine();
            sb.AppendLine(@"[HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Internet Settings]");
            foreach (var name in new[] { "ProxyEnable", "ProxyServer", "ProxyOverride", "AutoConfigURL" })
            {
                var v = key.GetValue(name);
                if (v == null) continue;
                if (v is int i) sb.AppendLine($"\"{name}\"=dword:{i:x8}");
                else sb.AppendLine($"\"{name}\"=\"" + v.ToString().Replace("\\", "\\\\") + "\"");
            }
            File.WriteAllText(file, sb.ToString(), new System.Text.UTF8Encoding(true));
            Log.Info("[网络修复] 代理设置已备份：" + file);
            return file;
        }
        catch (Exception ex)
        {
            Log.Warn("[网络修复] 代理备份失败：" + ex.Message);
            return null;
        }
    }

    /// <summary>读取当前网络概况，用于界面顶部摘要。</summary>
    public static string Describe()
    {
        try
        {
            var parts = new List<string>();
            var active = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up &&
                            n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
                .ToList();

            foreach (var n in active)
            {
                var ip = n.GetIPProperties().UnicastAddresses
                    .FirstOrDefault(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                    ?.Address.ToString();
                parts.Add($"{n.Name}{(string.IsNullOrEmpty(ip) ? "" : " " + ip)}");
            }
            return parts.Count == 0 ? "未检测到已连接的网络适配器" : "已连接：" + string.Join("，", parts);
        }
        catch (Exception ex) { return "读取网络状态失败：" + ex.Message; }
    }
}
