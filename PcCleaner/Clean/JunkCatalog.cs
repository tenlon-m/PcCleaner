namespace PcCleaner.Clean;

/// <summary>一个垃圾清理分类（对标管家的一行条目）。</summary>
public sealed class JunkCategory
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    /// <summary>展示给用户的说明 / 风险提示。</summary>
    public string Note { get; init; } = string.Empty;
    public bool DefaultChecked { get; init; }
    public bool IsRecycleBin { get; init; }
    /// <summary>只统计、只提示，不参与删除（如 Windows 升级残留，属 TrustedInstaller，强行删会破坏系统）。</summary>
    public bool ReportOnly { get; init; }
    public bool RemoveEmptyDirs { get; init; } = true;
    public List<string> Patterns { get; init; } = new();
}

public sealed class JunkCategoryResult
{
    public JunkCategory Category { get; init; }
    public long Size { get; set; }
    public long FileCount { get; set; }
    public List<string> Resolved { get; set; } = new();
    /// <summary>被用户排除名单整块跳过的路径（界面用来写「已排除 N 处」）。</summary>
    public List<string> Excluded { get; set; } = new();
    public string Error { get; set; }

    public string PathSummary
    {
        get
        {
            if (Resolved.Count == 0) return "（无可清理内容）";
            var first = Resolved[0];
            return Resolved.Count == 1 ? first : $"{first}  等 {Resolved.Count} 处";
        }
    }
}

/// <summary>内置清理清单：只放安全可删除的缓存/临时/日志目录，绝不碰系统核心与用户文档。</summary>
public static class JunkCatalog
{
    public static List<JunkCategory> Build() => new()
    {
        new JunkCategory
        {
            Id = "user-temp",
            Name = "用户临时文件",
            Note = "%TEMP%，正在被程序占用的文件会自动跳过",
            DefaultChecked = true,
            Patterns = { @"%TEMP%" }
        },
        new JunkCategory
        {
            Id = "win-temp",
            Name = "系统临时文件",
            Note = @"C:\Windows\Temp",
            DefaultChecked = true,
            Patterns = { @"%SystemRoot%\Temp" }
        },
        new JunkCategory
        {
            Id = "win-update",
            Name = "Windows 更新缓存",
            Note = @"SoftwareDistribution\Download，删除后需要时会重新下载",
            DefaultChecked = true,
            Patterns = { @"%SystemRoot%\SoftwareDistribution\Download" }
        },
        new JunkCategory
        {
            Id = "thumbcache",
            Name = "缩略图与图标缓存",
            Note = "资源管理器占用时会自动跳过，不影响文件本身",
            DefaultChecked = true,
            Patterns =
            {
                @"%LocalAppData%\Microsoft\Windows\Explorer\thumbcache_*.db",
                @"%LocalAppData%\Microsoft\Windows\Explorer\iconcache_*.db"
            }
        },
        new JunkCategory
        {
            Id = "chrome",
            Name = "Chrome 浏览器缓存",
            Note = "只清缓存，不删书签、密码、历史记录",
            DefaultChecked = true,
            Patterns =
            {
                @"%LocalAppData%\Google\Chrome\User Data\*\Cache",
                @"%LocalAppData%\Google\Chrome\User Data\*\Code Cache",
                @"%LocalAppData%\Google\Chrome\User Data\*\GPUCache",
                @"%LocalAppData%\Google\Chrome\User Data\ShaderCache",
                @"%LocalAppData%\Google\Chrome\User Data\GrShaderCache"
            }
        },
        new JunkCategory
        {
            Id = "edge",
            Name = "Edge 浏览器缓存",
            Note = "只清缓存，不删收藏、密码、历史记录",
            DefaultChecked = true,
            Patterns =
            {
                @"%LocalAppData%\Microsoft\Edge\User Data\*\Cache",
                @"%LocalAppData%\Microsoft\Edge\User Data\*\Code Cache",
                @"%LocalAppData%\Microsoft\Edge\User Data\*\GPUCache",
                @"%LocalAppData%\Microsoft\Edge\User Data\ShaderCache",
                @"%LocalAppData%\Microsoft\Edge\User Data\GrShaderCache"
            }
        },
        new JunkCategory
        {
            Id = "wer",
            Name = "错误报告缓存",
            Note = "Windows 错误报告（WER）存档与队列",
            DefaultChecked = true,
            Patterns =
            {
                @"%LocalAppData%\Microsoft\Windows\WER\ReportArchive",
                @"%LocalAppData%\Microsoft\Windows\WER\ReportQueue",
                @"%LocalAppData%\Microsoft\Windows\WER\Temp",
                @"%ProgramData%\Microsoft\Windows\WER\ReportArchive",
                @"%ProgramData%\Microsoft\Windows\WER\ReportQueue",
                @"%ProgramData%\Microsoft\Windows\WER\Temp"
            }
        },
        new JunkCategory
        {
            Id = "crashdumps",
            Name = "程序崩溃转储",
            Note = @"%LocalAppData%\CrashDumps",
            DefaultChecked = true,
            Patterns = { @"%LocalAppData%\CrashDumps" }
        },
        new JunkCategory
        {
            Id = "inetcache",
            Name = "系统网络缓存",
            Note = "INetCache，系统与 IE 内核组件的临时缓存",
            DefaultChecked = true,
            Patterns = { @"%LocalAppData%\Microsoft\Windows\INetCache" }
        },
        new JunkCategory
        {
            Id = "recycle",
            Name = "回收站",
            Note = "永久清空 C 盘回收站（不可恢复），默认不勾选；其他盘的回收站可用托盘右键「清空回收站（所有本地磁盘）」",
            DefaultChecked = false,
            IsRecycleBin = true
        },
        new JunkCategory
        {
            Id = "win-logs",
            Name = "系统日志文件",
            Note = @"C:\Windows\Logs，少量文件被占用会自动跳过；waasmedic（更新医生）日志属 SYSTEM 独占，不计入",
            DefaultChecked = false,
            Patterns = { @"%SystemRoot%\Logs" }
        },
        new JunkCategory
        {
            Id = "prefetch",
            Name = "预读取缓存",
            Note = "Prefetch，删除后首次启动程序会稍慢，会自动重建",
            DefaultChecked = false,
            Patterns = { @"%SystemRoot%\Prefetch" }
        },
        new JunkCategory
        {
            Id = "delivery-opt",
            Name = "传递优化缓存",
            Note = "Windows 更新与应用商店的点对点分发缓存，删除后系统需要时会重新下载",
            DefaultChecked = true,
            Patterns = { @"%SystemRoot%\ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache" }
        },
        new JunkCategory
        {
            Id = "win-root-bak",
            Name = "Windows 目录残留备份",
            Note = @"C:\Windows 根目录下的 *.bak / *.tmp（安装与更新留下的备份），不含子目录",
            DefaultChecked = true,
            Patterns = { @"%SystemRoot%\*.bak", @"%SystemRoot%\*.tmp" }
        },
        new JunkCategory
        {
            Id = "root-leftover",
            Name = "C 盘根目录残留文件",
            Note = @"只扫 C:\ 根目录一层（不递归）：*.tmp/*.log/*.old/*.bak/*.gid/*.chk/*._mp。若你自己在根目录放过同名文件，请先取消勾选",
            DefaultChecked = false,
            Patterns =
            {
                @"%SystemDrive%\*.tmp",
                @"%SystemDrive%\*.log",
                @"%SystemDrive%\*.old",
                @"%SystemDrive%\*.bak",
                @"%SystemDrive%\*.gid",
                @"%SystemDrive%\*.chk",
                @"%SystemDrive%\*._mp"
            }
        },
        new JunkCategory
        {
            Id = "inetcookies",
            Name = "IE / 系统 Cookie",
            Note = "会让部分网站与 IE 内核组件（旧版客户端、个别启动器）退出登录，默认不勾选",
            DefaultChecked = false,
            Patterns = { @"%LocalAppData%\Microsoft\Windows\INetCookies" }
        },
        new JunkCategory
        {
            Id = "recent",
            Name = "最近使用记录",
            Note = @"%AppData%\Microsoft\Windows\Recent 的快捷方式记录，只影响“最近使用”列表，不动文件本身",
            DefaultChecked = false,
            Patterns = { @"%AppData%\Microsoft\Windows\Recent" }
        },
        new JunkCategory
        {
            Id = "memdump",
            Name = "蓝屏内存转储",
            Note = @"C:\Windows\MEMORY.DMP 与 Minidump，只有排查蓝屏时才需要，常见几百 MB 到几 GB",
            DefaultChecked = false,
            Patterns = { @"%SystemRoot%\MEMORY.DMP", @"%SystemRoot%\Minidump" }
        },
        new JunkCategory
        {
            Id = "fontcache",
            Name = "字体缓存",
            Note = "删除后需重启，字体会自动重建；正在被字体服务占用的部分会自动跳过",
            DefaultChecked = false,
            Patterns = { @"%SystemRoot%\ServiceProfiles\LocalService\AppData\Local\FontCache" }
        },
        new JunkCategory
        {
            Id = "win-upgrade-leftover",
            Name = "Windows 升级残留（仅提示）",
            Note = @"Windows.old / $WINDOWS.~BT 等升级备份，属主是 TrustedInstaller，本程序不删；请用「设置→存储→临时文件」或 cleanmgr 勾「以前的 Windows 安装」释放",
            DefaultChecked = false,
            ReportOnly = true,
            Patterns =
            {
                @"%SystemDrive%\Windows.old",
                @"%SystemDrive%\$WINDOWS.~BT",
                @"%SystemDrive%\$WINDOWS.~WS"
            }
        },
        new JunkCategory
        {
            Id = "wechat",
            Name = "微信图片/视频缓存",
            Note = "微信聊天记录本身不在这些目录，请自行确认后再勾选",
            DefaultChecked = false,
            Patterns =
            {
                @"%UserProfile%\Documents\WeChat Files\*\FileStorage\Cache",
                @"%UserProfile%\Documents\WeChat Files\*\FileStorage\Video",
                @"%UserProfile%\Documents\WeChat Files\*\FileStorage\Image",
                @"%UserProfile%\Documents\xwechat_files\*\msg\attach",
                @"%UserProfile%\Documents\xwechat_files\*\msg\video"
            }
        },
        new JunkCategory
        {
            Id = "qq",
            Name = "QQ 缓存",
            Note = "仅清理临时缓存目录，不涉及聊天记录",
            DefaultChecked = false,
            Patterns =
            {
                @"%LocalAppData%\Tencent\QQ\Temp",
                @"%UserProfile%\Documents\Tencent Files\*\nt_qq\nt_temp"
            }
        }
    };
}
