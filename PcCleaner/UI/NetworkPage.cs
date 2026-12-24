using System.Windows.Forms;
using PcCleaner.Core;

namespace PcCleaner.UI;

/// <summary>【网络修复】页：DNS 缓存、Winsock、TCP/IP、IP 续租、代理清理与连通性检测，输出实时显示。</summary>
public sealed class NetworkPage : ToolPageBase
{
    private readonly TextBox _output = new();
    private readonly Label _summary = new();
    private bool _busy;

    public NetworkPage(MainForm host) : base(host,
        "网络修复",
        "上不了网、能上 QQ 打不开网页、WiFi 显示已连接但没网时，按顺序点下面几个按钮即可，多数情况「刷新 DNS + 清代理」就能解决。",
        "提示：重置 Winsock / TCP-IP 之后需要重启电脑才彻底生效；修复不会删除任何个人文件。")
    {
        var wrap = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, BackColor = Theme.Bg };
        wrap.RowStyles.Add(new RowStyle(SizeType.Absolute, 28f));
        wrap.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        _summary.AutoSize = true;
        _summary.Font = Theme.Bold9;
        _summary.ForeColor = Theme.Primary;
        wrap.Controls.Add(_summary, 0, 0);

        _output.Dock = DockStyle.Fill;
        _output.Multiline = true;
        _output.ReadOnly = true;
        _output.ScrollBars = ScrollBars.Vertical;
        _output.Font = new Font("Consolas", 9.5f);
        _output.BackColor = Color.White;
        _output.BorderStyle = BorderStyle.FixedSingle;
        _output.WordWrap = true;
        wrap.Controls.Add(_output, 0, 1);
        Body.Controls.Add(wrap);

        AddButton("刷新 DNS", async (s, e) => await Run("刷新 DNS 缓存", NetworkTools.FlushDns), primary: true, width: 96);
        AddButton("清除代理设置", async (s, e) =>
        {
            if (!DangerConfirmForm.Ask(FindForm(), "清除代理设置",
                    "将删除当前用户的系统代理配置，删前会先导出 .reg 备份。",
                    new[]
                    {
                        "删除 ProxyEnable / ProxyServer / ProxyOverride / AutoConfigURL 四个值",
                        "备份文件写到 %AppData%\\PcCleaner\\regbackup\\，需要时双击可还原",
                        "如果你正在用代理/VPN 上网，清完后这些软件可能需要重新设置"
                    })) return;
            await RunProxy();
        }, width: 110);
        AddButton("重置 Winsock", async (s, e) =>
        {
            if (!DangerConfirmForm.Ask(FindForm(), "重置 Winsock",
                    "这是系统级网络操作，会影响本机所有网络连接。",
                    new[]
                    {
                        "会重置 Winsock 目录，执行后网络可能短暂断开",
                        "必须重启电脑才彻底生效",
                        "第三方 LSP 组件（部分 VPN、加速器、杀毒软件的网络防护）可能需要重装才能恢复",
                        "不会删除任何个人文件"
                    })) return;
            await Run("重置 Winsock", NetworkTools.ResetWinsock);
        }, width: 104);
        AddButton("重置 TCP/IP", async (s, e) =>
        {
            if (!DangerConfirmForm.Ask(FindForm(), "重置 TCP/IP",
                    "这是系统级网络操作，会重写本机 TCP/IP 协议栈配置。",
                    new[]
                    {
                        "会重置 IP 参数与路由相关配置，执行后网络可能短暂断开",
                        "必须重启电脑才彻底生效",
                        "手工配置过的静态 IP、自定义路由可能需要重新设置（建议先截图 ipconfig /all）",
                        "不会删除任何个人文件"
                    })) return;
            await Run("重置 TCP/IP", NetworkTools.ResetTcpIp);
        }, width: 100);
        AddButton("重新获取 IP", async (s, e) => await Run("重新获取 IP 地址", NetworkTools.RenewIp), width: 104);
        AddButton("连通性测试", async (s, e) => await RunConnectivity(), width: 100);
        AddButton("查看网络配置", async (s, e) => await Run("网络配置", NetworkTools.ShowConfig), width: 110);

        ReloadSummary();
        Append("点上面的按钮开始修复。所有操作都有输出，方便你判断到底卡在哪一步。\n");
    }

    public void ReloadSummary()
    {
        _summary.Text = "●  " + NetworkTools.Describe();
    }

    private void Append(string text)
    {
        if (_output.IsDisposed) return;
        _output.AppendText(text + Environment.NewLine);
        _output.SelectionStart = _output.TextLength;
        _output.ScrollToCaret();
    }

    private async Task Run(string title, Func<Task<(int code, string output)>> action)
    {
        if (_busy) return;
        _busy = true;
        Say("正在执行：" + title + "…");
        Append($"\n===== {title} =====");
        try
        {
            var (code, output) = await action();
            Append(string.IsNullOrWhiteSpace(output) ? "（无输出）" : output.TrimEnd());
            var needsAdmin = output.Contains("elevation", StringComparison.OrdinalIgnoreCase) ||
                             output.Contains("需要提升", StringComparison.Ordinal) ||
                             output.Contains("管理员", StringComparison.Ordinal);
            if (needsAdmin)
            {
                Append("-> 该操作需要管理员权限：请关掉本工具，右键【以管理员身份运行】后再试。");
                Say(title + " 需要管理员权限", true);
            }
            else
            {
                Append(code == 0 ? "-> 完成" : $"-> 返回码 {code}（有提示信息可忽略，重启后生效）");
                Say(title + (code == 0 ? " 完成" : " 结束（返回码 " + code + "）"), code != 0);
            }
            if (title.Contains("Winsock") || title.Contains("TCP"))
                Append("注意：重置网络协议栈后建议重启电脑。");
        }
        catch (Exception ex)
        {
            Log.Error("网络修复失败：" + title, ex);
            Append("执行失败：" + ex.Message);
            Say("执行失败：" + ex.Message, true);
        }
        finally
        {
            _busy = false;
            ReloadSummary();
        }
    }

    private Task RunProxy()
    {
        if (_busy) return Task.CompletedTask;
        _busy = true;
        Say("正在清除代理设置…");
        Append("\n===== 清除代理设置 =====");
        try
        {
            var (ok, message) = NetworkTools.ResetProxy();
            Append(message);
            Say(message, !ok);
        }
        catch (Exception ex)
        {
            Append("失败：" + ex.Message);
            Say("清除代理失败：" + ex.Message, true);
        }
        finally { _busy = false; }
        return Task.CompletedTask;
    }

    private async Task RunConnectivity()
    {
        if (_busy) return;
        _busy = true;
        Append("\n===== 连通性测试 =====");
        try
        {
            Say("正在 ping 223.5.5.5 …");
            var ping = await NetworkTools.PingGateway();
            Append("【IP 连通性】");
            Append(string.IsNullOrWhiteSpace(ping.output) ? "（无输出）" : ping.output.TrimEnd());

            Say("正在测试域名解析 …");
            var dns = await NetworkTools.ResolveDns();
            Append("【域名解析】");
            Append(string.IsNullOrWhiteSpace(dns.output) ? "（无输出）" : dns.output.TrimEnd());

            var pingOk = ping.code == 0 && ping.output.Contains("TTL=");
            var dnsOk = dns.output.Contains("Address", StringComparison.OrdinalIgnoreCase) ||
                        dns.output.Contains("地址", StringComparison.OrdinalIgnoreCase);

            var verdict = pingOk && dnsOk ? "网络正常：能连通外网，域名解析也没问题。"
                : pingOk && !dnsOk ? "能连 IP 但解析不了域名 → 点【刷新 DNS 缓存】，或把 DNS 改成 223.5.5.5 / 114.114.114.114。"
                : "连 IP 都不通 → 检查网线或 WiFi，或点【重置 Winsock】【重置 TCP/IP】后重启。";
            Append("结论：" + verdict);
            Say("连通性测试完成：" + verdict, !(pingOk && dnsOk));
        }
        catch (Exception ex)
        {
            Append("测试失败：" + ex.Message);
            Say("连通性测试失败：" + ex.Message, true);
        }
        finally
        {
            _busy = false;
            ReloadSummary();
        }
    }
}
