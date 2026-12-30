using System.Windows.Forms;
using PcCleaner.Core;
using PcCleaner.Migrate;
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

        // 命令行自检回收站盘点：PcCleaner.exe --recycle-scan
        // 走的是托盘「清空回收站」窗口同一段扫描代码（只读，不动任何文件）。
        if (argv.Length >= 2 && argv[1].Equals("--recycle-scan", StringComparison.OrdinalIgnoreCase))
        {
            RunCliRecycleScan();
            return;
        }

        // 调试用：直接打开某个目录的空间分析窗口（便于截图与验收）
        if (argv.Length >= 2 && argv[1].Equals("--space-map", StringComparison.OrdinalIgnoreCase))
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            var start = argv.Length >= 3 ? argv[2] : @"C:\";
            Application.Run(new SpaceMapDialog(start));
            return;
        }

        // 调试用：直接打开「回收站明细与清空」窗口（等同于托盘右键点那一项），方便截图与验收
        if (argv.Length >= 2 && argv[1].Equals("--recycle-dialog", StringComparison.OrdinalIgnoreCase))
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new RecycleBinDialog());
            return;
        }

        // 命令行自检：一级目录占用统计（PcCleaner.exe --dirsize "<目录>"），便于真机核对耗时与结果
        if (argv.Length >= 3 && argv[1].Equals("--dirsize", StringComparison.OrdinalIgnoreCase))
        {
            RunCliDirSize(argv[2]);
            return;
        }

        // 命令行自检/脚本化：排除名单（PcCleaner.exe --exclude list|add <路径>|remove <路径>|clear|test <路径>）
        if (argv.Length >= 2 && argv[1].Equals("--exclude", StringComparison.OrdinalIgnoreCase))
        {
            RunCliExclude(argv);
            return;
        }

        // 命令行自检占用查询：PcCleaner.exe --unlock-scan "<路径>"
        // 走的是「解除占用」窗口同一段 Restart Manager 查询代码，把结果打到标准输出，便于真机核对。
        if (argv.Length >= 3 && argv[1].Equals("--unlock-scan", StringComparison.OrdinalIgnoreCase))
        {
            RunCliUnlockScan(argv[2]);
            return;
        }

        // 资源管理器右键「解除占用」：PcCleaner.exe --unlock "<文件或文件夹路径>"
        // 必须放在单实例互斥体之前，否则第二个进程会先弹「程序已经在运行」而打不开这个窗口。
        if (argv.Length >= 2 && argv[1].Equals("--unlock", StringComparison.OrdinalIgnoreCase))
        {
            var target = argv.Length >= 3 ? argv[2] : "";
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.ThreadException += (s, e) => Log.Error("解除占用窗口异常", e.Exception);

            if (string.IsNullOrWhiteSpace(target) || (!File.Exists(target) && !Directory.Exists(target)))
            {
                MessageBox.Show("没有拿到要检查的文件或文件夹路径。\n请从资源管理器里右键目标 →「解除文件/文件夹占用（PcCleaner）」。",
                    "解除文件/文件夹占用", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            Application.Run(new UnlockDialog(target));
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

    private static void RunCliUnlockScan(string path)
    {
        var sb = new System.Text.StringBuilder();
        try
        {
            sb.AppendLine("version=" + AppInfo.Version);
            sb.AppendLine("target=" + path);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var scan = RestartManager.Scan(path);
            sw.Stop();
            sb.AppendLine("elapsed=" + sw.ElapsedMilliseconds + "ms");
            sb.AppendLine($"exists={scan.Exists} isDir={scan.IsDirectory} filesChecked={scan.FilesChecked} " +
                          $"dirHandleFree={(scan.DirectoryHandleFree.HasValue ? scan.DirectoryHandleFree.ToString() : "n/a")} " +
                          $"exclusiveOpenOk={(scan.ExclusiveOpenOk.HasValue ? scan.ExclusiveOpenOk.ToString() : "n/a")} busy={scan.Busy}");
            sb.AppendLine("lockers=" + scan.Lockers.Count);
            foreach (var l in scan.Lockers)
                sb.AppendLine($"  * {l.ProcessName} pid={l.Pid} type={l.AppTypeText} service={l.ServiceName} app={l.AppName} " +
                              $"canKill={l.CanKill} block={l.BlockReason} exe={l.ExePath} restartable={l.Restartable}");
            foreach (var p in scan.Problems) sb.AppendLine("  ! " + p);
        }
        catch (Exception ex)
        {
            sb.AppendLine("ERROR " + ex);
        }
        try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "pc_unlock_scan.txt"), sb.ToString(), System.Text.Encoding.UTF8); }
        catch { }
        Console.WriteLine(sb.ToString());
    }

    private static void RunCliDirSize(string dir)
    {
        var sb = new System.Text.StringBuilder();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var cfg = AppConfig.Load();
            var nodes = DirSizeMap.ScanAsync(dir, CancellationToken.None, null).GetAwaiter().GetResult();
            sb.AppendLine($"dir={dir}");
            sb.AppendLine($"elapsed_ms={sw.ElapsedMilliseconds}");
            sb.AppendLine($"items={nodes.Count}");
            foreach (var n in nodes)
                sb.AppendLine($"{n.SizeText}\t{n.PercentText}\t{(n.IsDir ? "dir" : "file")}\t{(n.Excluded ? "excluded" : "")}\t{n.Name}");
            sb.AppendLine("share_sum=" + nodes.Sum(n => n.Share).ToString("F4"));
        }
        catch (Exception ex) { sb.AppendLine("ERROR " + ex); }
        var outFile = Path.Combine(Path.GetTempPath(), "pc_dirsize.txt");
        try { File.WriteAllText(outFile, sb.ToString(), System.Text.Encoding.UTF8); } catch { }
        Console.WriteLine(sb.ToString());
    }

    /// <summary>
    /// 排除名单的命令行入口：list / add &lt;路径&gt; / remove &lt;路径&gt; / clear / test &lt;路径&gt;
    /// 走的是界面上同一个 ExcludeList，方便脚本化验收（也方便排查"为什么这个目录没被清理"）。
    /// </summary>
    private static void RunCliExclude(string[] argv)
    {
        var sb = new System.Text.StringBuilder();
        try
        {
            var cfg = AppConfig.Load();   // Load 内部已 ExcludeList.Bind
            // argv[0]=exe, argv[1]=--exclude, argv[2]=子命令, argv[3]=路径
            var action = argv.Length >= 3 ? argv[2].ToLowerInvariant() : "list";
            var arg = argv.Length >= 4 ? argv[3] : "";

            switch (action)
            {
                case "add":
                    sb.AppendLine(ExcludeList.Add(arg, out var addErr) ? "add=ok" : "add=fail " + addErr);
                    break;
                case "remove":
                    sb.AppendLine(ExcludeList.Remove(arg) ? "remove=ok" : "remove=fail 不在名单里");
                    break;
                case "clear":
                    ExcludeList.Clear();
                    sb.AppendLine("clear=ok");
                    break;
                case "test":
                    var norm = ExcludeList.NormalizePath(arg);
                    sb.AppendLine("test=" + (ExcludeList.IsExcluded(norm) ? "excluded" : "not-excluded"));
                    sb.AppendLine("normalized=" + norm);
                    break;
                default:
                    break;
            }

            sb.AppendLine("version=" + AppInfo.Version);
            sb.AppendLine("count=" + ExcludeList.Count);
            foreach (var p in ExcludeList.Roots) sb.AppendLine("  * " + p + (Directory.Exists(p) || File.Exists(p) ? "" : "  (已不存在)"));
            GC.KeepAlive(cfg);
        }
        catch (Exception ex)
        {
            sb.AppendLine("ERROR " + ex);
        }
        try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "pc_exclude.txt"), sb.ToString(), System.Text.Encoding.UTF8); }
        catch { }
        Console.WriteLine(sb.ToString());
    }

    private static void RunCliRecycleScan()
    {
        var sb = new System.Text.StringBuilder();
        try
        {
            sb.AppendLine("version=" + AppInfo.Version);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var drives = PcCleaner.Clean.RecycleBinInspector.Scan(null, CancellationToken.None);
            sw.Stop();
            sb.AppendLine("elapsed=" + sw.ElapsedMilliseconds + "ms");
            foreach (var d in drives)
            {
                sb.AppendLine($"[{d.DriveName}] 文件夹={d.Folders} 文件={d.Files} 合计={d.ItemCount} 大小={d.SizeText} " +
                              $"系统口径={d.QueryCount}项/{Fmt.Size(d.QuerySize)} BinFound={d.BinsFound}");
                foreach (var p in d.Problems) sb.AppendLine("  ! " + p);
                foreach (var e in d.Entries.OrderByDescending(x => x.Bytes).Take(8))
                    sb.AppendLine($"   - {(e.IsFolder ? "[文件夹]" : "[文件]")} {e.Name} | {Fmt.Size(e.Bytes)} | " +
                                  $"{(e.OriginalPath.Length > 0 ? e.OriginalPath : "(无原路径)")} | " +
                                  $"{(e.DeletedAt.HasValue ? e.DeletedAt.Value.ToString("yyyy-MM-dd HH:mm") : "-")}");
                sb.AppendLine($"   文件夹条目 {d.Folders} 个，合计 {Fmt.Size(d.Entries.Where(x => x.IsFolder).Sum(x => x.Bytes))}；" +
                              $"文件条目 {d.Files} 个，合计 {Fmt.Size(d.Entries.Where(x => !x.IsFolder).Sum(x => x.Bytes))}");
                foreach (var e in d.Entries.Where(x => x.IsFolder).OrderByDescending(x => x.Bytes).Take(3))
                    sb.AppendLine($"   * [文件夹样例] {e.Name} | {Fmt.Size(e.Bytes)} | {(e.OriginalPath.Length > 0 ? e.OriginalPath : "(无原路径)")}");
            }
        }
        catch (Exception ex) { sb.AppendLine("exception=" + ex); }

        try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "pc_recycle_probe.txt"), sb.ToString(), System.Text.Encoding.UTF8); }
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
