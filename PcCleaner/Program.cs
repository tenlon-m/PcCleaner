using System.Windows.Forms;
using PcCleaner.Core;
using PcCleaner.UI;

namespace PcCleaner;

internal static class Program
{
    private static Mutex _mutex;

    [STAThread]
    private static void Main()
    {
        // 命令行试翻：PcCleaner.exe --translate "单词" [--engine online-mymemory] [--to zh-CN]
        // 不走界面，直接把引擎返回的内容打到标准输出，便于排查某个引擎到底回了什么。
        var argv = Environment.GetCommandLineArgs();
        if (argv.Length >= 3 && argv[1].Equals("--translate", StringComparison.OrdinalIgnoreCase))
        {
            RunCliTranslate(argv);
            return;
        }

        // 命令行自检卸载残留：PcCleaner.exe --uninst-scan "软件名" [--delete]
        // 走的是界面完全相同的扫描/删除代码，把结果写到临时文件，方便在真机上核对。
        if (argv.Length >= 3 && argv[1].Equals("--uninst-scan", StringComparison.OrdinalIgnoreCase))
        {
            RunCliUninstallScan(argv);
            return;
        }

        // 命令行自检全系统卸载残留：PcCleaner.exe --residue-scan
        // 走的是「程序卸载与残留」页里「扫全系统」按钮同一段扫描代码。
        if (argv.Length >= 2 && argv[1].Equals("--residue-scan", StringComparison.OrdinalIgnoreCase))
        {
            RunCliResidueScan(argv.Any(a => a.Equals("--all-drives", StringComparison.OrdinalIgnoreCase)));
            return;
        }

        // 命令行自检启动项说明：PcCleaner.exe --startup-list
        // 走的是「开机启动项」页同一段扫描 + 功能说明代码。
        if (argv.Length >= 2 && argv[1].Equals("--startup-list", StringComparison.OrdinalIgnoreCase))
        {
            RunCliStartupList();
            return;
        }

        // 命令行查看/开关开机自启：PcCleaner.exe --autostart [status|on|off]
        // 走的和设置页、托盘菜单同一段代码（计划任务优先，失败退回 HKCU Run）。
        if (argv.Length >= 2 && argv[1].Equals("--autostart", StringComparison.OrdinalIgnoreCase))
        {
            RunCliAutoStart(argv.Length >= 3 ? argv[2] : "status");
            return;
        }

        // 开机自启登记的命令里带 --minimized：登录后直接待在托盘，不弹主界面
        if (argv.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase)))
            MainForm.StartMinimized = true;

        _mutex = new Mutex(true, "PcCleaner_SingleInstance_v1", out var createdNew);
        if (!createdNew)
        {
            MessageBox.Show("程序已经在运行，请在任务栏或系统托盘中打开。", "电脑清理与C盘瘦身",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        Application.ThreadException += (s, e) => Log.Error("界面线程异常", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            Log.Error("未处理异常", e.ExceptionObject as Exception ?? new Exception("未知异常"));
        TaskScheduler.UnobservedTaskException += (s, e) =>
        {
            Log.Error("后台任务异常", e.Exception);
            e.SetObserved();
        };

        try
        {
            Application.Run(new MainForm());
        }
        catch (Exception ex)
        {
            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "PcCleaner_startup_error.txt"), ex.ToString());
            }
            catch { }
            Log.Error("启动失败", ex);
            throw;
        }
        finally
        {
            GC.KeepAlive(_mutex);
        }
    }

    private static void RunCliResidueScan(bool allDrives = false)    {
        var sb = new System.Text.StringBuilder();
        try
        {
            sb.AppendLine("version=" + AppInfo.Version);
            sb.AppendLine("allDrives=" + allDrives);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var items = PcCleaner.Clean.ResidueScanner.Scan(null, CancellationToken.None, allDrives);
            sw.Stop();
            sb.AppendLine("elapsed=" + sw.ElapsedMilliseconds + "ms");
            sb.AppendLine("items=" + items.Count);
            foreach (var it in items)
                sb.AppendLine($"  [{it.KindText}] {it.Name} | {(it.Kind == PcCleaner.Clean.ResidueKind.BrokenEntry ? it.FullRegistry : it.TargetPath)} | {it.Detail}");
        }
        catch (Exception ex)
        {
            sb.AppendLine("exception=" + ex);
        }

        try
        {
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "pc_residue_probe.txt"), sb.ToString(), System.Text.Encoding.UTF8);
        }
        catch { }
        Console.WriteLine(sb.ToString());
    }

    private static void RunCliStartupList()
    {
        var sb = new System.Text.StringBuilder();
        try
        {
            sb.AppendLine("version=" + AppInfo.Version);
            var items = PcCleaner.Clean.StartupItems.ScanWithHints(CancellationToken.None);
            sb.AppendLine("items=" + items.Count);
            foreach (var it in items)
                sb.AppendLine($"  {it.Name} | {it.SourceText}/{it.Location} | {it.StatusText} | 建议={it.AdviceText} | {it.Description} | {it.Command}");
        }
        catch (Exception ex) { sb.AppendLine("exception=" + ex); }

        try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "pc_startup_probe.txt"), sb.ToString(), System.Text.Encoding.UTF8); }
        catch { }
        Console.WriteLine(sb.ToString());
    }

    private static void RunCliAutoStart(string action)
    {
        var sb = new System.Text.StringBuilder();
        try
        {
            sb.AppendLine("version=" + AppInfo.Version);
            sb.AppendLine("exe=" + AutoStart.CurrentExe);
            sb.AppendLine("expected=" + AutoStart.ExpectedCommand);
            sb.AppendLine("isAdmin=" + SafeIsAdmin());

            if (action.Equals("on", StringComparison.OrdinalIgnoreCase))
            {
                var ok = AutoStart.Enable(out var msg);
                sb.AppendLine("enable=" + ok);
                sb.AppendLine("message=" + msg.Replace("\r", "").Replace("\n", " / "));
            }
            else if (action.Equals("off", StringComparison.OrdinalIgnoreCase))
            {
                var ok = AutoStart.Disable(out var msg);
                sb.AppendLine("disable=" + ok);
                sb.AppendLine("message=" + msg.Replace("\r", "").Replace("\n", " / "));
            }

            var st = AutoStart.Query();
            sb.AppendLine("enabled=" + st.Enabled);
            sb.AppendLine("method=" + st.Method);
            sb.AppendLine("methodText=" + st.MethodText);
            sb.AppendLine("registeredExe=" + (st.RegisteredExe ?? ""));
            sb.AppendLine("registeredArgs=" + (st.RegisteredArgs ?? ""));
            sb.AppendLine("problem=" + (st.Problem ?? ""));
            sb.AppendLine("describe=" + AutoStart.Describe(st));
        }
        catch (Exception ex)
        {
            sb.AppendLine("exception=" + ex);
        }

        try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "pc_autostart_probe.txt"), sb.ToString(), System.Text.Encoding.UTF8); }
        catch { }
        Console.WriteLine(sb.ToString());
    }

    private static bool SafeIsAdmin()
    {
        try
        {
            return new System.Security.Principal.WindowsPrincipal(
                System.Security.Principal.WindowsIdentity.GetCurrent())
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    private static void RunCliUninstallScan(string[] argv)    {
        var sb = new System.Text.StringBuilder();
        try
        {
            string key = argv[2];
            bool doDelete = argv.Any(a => a.Equals("--delete", StringComparison.OrdinalIgnoreCase));
            sb.AppendLine("key=" + key);
            sb.AppendLine("version=" + AppInfo.Version);

            var list = PcCleaner.Clean.InstalledPrograms.Load();
            var p = list.FirstOrDefault(x => x.Name.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0);
            if (p == null)
            {
                sb.AppendLine("program=NOT FOUND");
            }
            else
            {
                sb.AppendLine("program=" + p.Name);
                sb.AppendLine("publisher=" + p.Publisher);
                sb.AppendLine("location=" + p.InstallLocation);
                sb.AppendLine("uninstall=" + p.UninstallString);
                sb.AppendLine("canUninstall=" + p.CanUninstall);

                var items = PcCleaner.Clean.UninstallLeftoverScanner.Scan(p, null, CancellationToken.None);
                sb.AppendLine("items=" + items.Count);
                foreach (var it in items)
                {
                    sb.AppendLine($"  [{it.KindText}] {it.Name} | {it.Path} | {it.SizeText} | protected={it.IsProtected} {it.ProtectedReason}");
                }

                if (doDelete)
                {
                    int ok = 0, fail = 0;
                    foreach (var it in items.Where(x => !x.IsProtected).ToList())
                    {
                        if (PcCleaner.Clean.UninstallLeftoverScanner.Delete(it, out var err)) ok++;
                        else { fail++; sb.AppendLine("  DELETE FAIL: " + it.Path + " | " + err); }
                    }
                    sb.AppendLine($"deleted={ok} failed={fail}");

                    var again = PcCleaner.Clean.UninstallLeftoverScanner.Scan(p, null, CancellationToken.None);
                    sb.AppendLine("itemsAfterDelete=" + again.Count);
                }
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine("exception=" + ex);
        }

        try
        {
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "pc_uninst_probe.txt"), sb.ToString(), System.Text.Encoding.UTF8);
        }
        catch { }
        Console.WriteLine(sb.ToString());
    }

    private static void RunCliTranslate(string[] argv)
    {
        try
        {
            var cfg = AppConfig.Load();
            string text = argv[2];
            for (int i = 3; i < argv.Length - 1; i++)
            {
                if (argv[i].Equals("--engine", StringComparison.OrdinalIgnoreCase)) cfg.TranslateEngine = argv[i + 1];
                else if (argv[i].Equals("--to", StringComparison.OrdinalIgnoreCase)) cfg.TargetLang = argv[i + 1];
                else if (argv[i].Equals("--model", StringComparison.OrdinalIgnoreCase)) cfg.GgufModel = argv[i + 1];
            }

            var tr = new PcCleaner.Translate.Translator();
            var r = tr.TranslateAsync(text, cfg, CancellationToken.None).GetAwaiter().GetResult();
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("engine=" + cfg.TranslateEngine);
            sb.AppendLine("ok=" + r.Ok);
            sb.AppendLine("provider=" + r.Provider);
            sb.AppendLine("elapsed=" + r.ElapsedMs + "ms");
            sb.AppendLine("error=" + (r.Error ?? ""));
            sb.AppendLine("text=" + (r.Text ?? "").Replace("\r", "").Replace("\n", "\\n"));
            var outPath = Path.Combine(Path.GetTempPath(), "pc_translate_probe.txt");
            File.WriteAllText(outPath, sb.ToString(), System.Text.Encoding.UTF8);
        }
        catch (Exception ex)
        {
            Console.WriteLine("exception=" + ex);
        }
    }
}
