using System.Diagnostics;
using PcCleaner.Core;

namespace PcCleaner.Clean;

public enum StartupAdvice
{
    /// <summary>建议保留：禁了会影响系统功能 / 硬件 / 安全 / 输入。</summary>
    Keep,
    /// <summary>看情况：看你要不要这个功能（同步、远程、容器、本地模型服务等）。</summary>
    Careful,
    /// <summary>可以禁用：升级器、助手、推广、预加载之类，禁了基本没影响。</summary>
    CanDisable,
    /// <summary>目标程序已不存在（死链），禁或删都行。</summary>
    Broken,
    /// <summary>未收录：没有可靠信息，先看路径再决定。</summary>
    Unknown
}

/// <summary>
/// 给每个自启项配一句“这是做什么的”+ 一条启用/禁用建议。
/// 匹配不只看名字：还看 exe 文件名、命令行里的完整路径、以及路径里的厂商目录名，
/// 所以装在 D:\Program Files\ 之类非系统盘的软件一样能认出来（v1.5.8）。
/// 查不到再读 exe 的版本信息凑描述，最后兜底写“未收录”，绝不给“放心禁用”这种没有依据的结论。
/// </summary>
public static class StartupHints
{
    private sealed record Rule(string[] Keys, string Summary, StartupAdvice Advice);

    // 关键字一律小写比较；命中顺序即优先级（越具体的放前面，厂商目录类放后面）
    private static readonly Rule[] Rules =
    {
        // —— 系统 / 硬件 / 安全：建议保留 ——
        new(new[] { "ctfmon" }, "Windows 输入法框架（文本服务），管中文输入法与候选词框", StartupAdvice.Keep),
        new(new[] { "securityhealthsystray", "windows security", "msmpeng", "windefend" }, "Windows 安全中心托盘图标 / 自带杀毒（Microsoft Defender）", StartupAdvice.Keep),
        new(new[] { "rtkauduservice", "realtek" }, "Realtek 声卡驱动的后台服务，管音频设备热插拔与音效", StartupAdvice.Keep),
        new(new[] { "igfxtray", "igfxhk", "igfxpers", "intelgraphics", "intel(r) graphics" }, "Intel 核显驱动托盘与热键（亮度、旋转、外接屏切换）", StartupAdvice.Keep),
        new(new[] { "nvdisplay.container", "nvtray", "nvidia", "nvcontainer" }, "NVIDIA 显卡驱动的显示容器服务 / 托盘", StartupAdvice.Keep),
        new(new[] { @"\amd\", "radeon", "atic" }, "AMD 显卡驱动的控制面板 / 托盘", StartupAdvice.Keep),
        new(new[] { "synaptics", "alps", "etdctrl", "touchpad", "elan" }, "笔记本触摸板驱动（手势、防误触）", StartupAdvice.Keep),
        new(new[] { "killer", "rivet", "bluetooth", "btwdins" }, "网卡 / 蓝牙驱动的后台服务，管连网与蓝牙设备", StartupAdvice.Keep),
        new(new[] { "huorong", "hipsdaemon", "sysdiag", "360sd", "360tray", "360safe", "qqpcmgr", "qqpctray", "duba", "ksafe", "kav", "avp", "mcafee", "nortonsecurity", "eset", "kaspersky" }, "安全软件（杀毒 / 防护），关掉会少一层实时防护", StartupAdvice.Keep),
        new(new[] { "sogouinput", "sogoupinyin", "搜狗拼音", "qqpinyin", "baidupinyin", "baiduime", "wechatinput", "wubi", "inputmethod", @"\ime\" }, "输入法相关组件，禁了可能打不出中文或丢词库", StartupAdvice.Keep),

        // —— 品牌机管家：看情况 ——
        new(new[] { "lenovovantage", "lenovo", "vantage", "huaweipcmanager", "pcmanager", "mypcmanager", "honor", "xiaomi", "redmi", "mipcmanager" }, "品牌机管家：电池养护、风扇曲线、驱动更新（笔记本建议留着）", StartupAdvice.Careful),
        new(new[] { "asus", "armoury", "msi", "dragon center", "gigabyte", "aorus", "acer", "predator", "dell", "alienware", "omen" }, "整机厂商的控制中心 / 灯效与风扇调节，禁了硬件照用但调不了曲线", StartupAdvice.Careful),

        // —— 打印 / 外设 ——
        new(new[] { "pt3380", "pantum", "epepson", "epson", "hpq", "canon", "brother", "ricoh", "kyocera" }, "打印机状态监控（墨量、卡纸提示），禁了照样能打印，只是看不到提示", StartupAdvice.CanDisable),
        new(new[] { "icue", "corsair", "razer", "synapse", "logitech", "lghub", "ghub", "steelseries", "aura", "rgb" }, "外设的灯效 / 宏驱动：禁了键鼠照用，只是灯效和自定义宏不生效", StartupAdvice.CanDisable),
        new(new[] { "nahimic", "dolby", "waves", "sonicstudio" }, "音效增强组件，禁了声音回到系统默认音效（声卡驱动本身不受影响）", StartupAdvice.Careful),

        // —— 本机开发 / 模型相关 ——
        new(new[] { "ollama" }, "Ollama 本地大模型服务（ollama app.exe）：开机后在后台跑模型，禁了要用时得自己手动启动", StartupAdvice.Careful),
        new(new[] { "docker desktop", "com.docker" }, "Docker Desktop：开机拉起虚拟机与容器引擎，禁了要用容器时得手动开", StartupAdvice.Careful),
        new(new[] { "wsl", "vmmem" }, "WSL / 虚拟机相关后台组件", StartupAdvice.Careful),
        new(new[] { "vmware", "vmtoolsd", "vmware-hostd", "virtualbox", "vbox" }, "虚拟机平台的后台服务，不开虚拟机时禁了没影响", StartupAdvice.Careful),
        new(new[] { "mysql", "postgres", "sqlserver", "redis", "mongodb", "navicat" }, "数据库 / 数据库客户端常驻（自启服务或连接器），禁了要用时得手动起", StartupAdvice.Careful),
        new(new[] { "cherry studio", "cherrystudio" }, "Cherry Studio 客户端自启（多模型聊天客户端），禁了手动开就行", StartupAdvice.CanDisable),
        new(new[] { "joycode", "codearts", "cursor", "vscode", "code.exe" }, "代码编辑器 / AI 编码插件的后台组件，禁了不影响手动打开编辑器", StartupAdvice.CanDisable),
        new(new[] { "jetbrains", "toolbox", "idea", "pycharm", "webstorm", "clion", "goland", "datagrip", "rider", "android studio", "studio64" }, "IDE / JetBrains Toolbox 的常驻更新器，禁了不影响打开项目", StartupAdvice.CanDisable),
        new(new[] { "python", "py.exe", "pip", "conda", "anaconda", "jupyter" }, "Python 环境相关自启（多为安装器或环境服务的残留），禁了不影响命令行跑脚本", StartupAdvice.CanDisable),
        new(new[] { "node", "npm", "yarn", "pnpm", "git", "gitbash" }, "Node / Git 工具链的常驻组件（多为更新检查），禁了不影响命令行使用", StartupAdvice.CanDisable),
        new(new[] { "unity", "unreal" }, "游戏引擎的许可 / 更新组件，禁了不影响打开工程", StartupAdvice.CanDisable),
        new(new[] { "autocad", "acad", "revit", "3dsmax", "maya", "solidworks", "sketchup", "coreldraw", "inventor" }, "设计 / 工程软件的许可校验服务，禁了下次打开可能要重新激活，谨慎", StartupAdvice.Careful),

        // —— 同步盘 / 网盘：看情况 ——
        new(new[] { "onedrive" }, "OneDrive 同步盘：开机同步云端文件", StartupAdvice.Careful),
        new(new[] { "baidunetdisk", "baidu yun", "yunguanjia" }, "百度网盘客户端：开机后常驻同步 / 上传下载", StartupAdvice.Careful),
        new(new[] { "adrive", "aliyundrive", "阿里云盘" }, "阿里云盘客户端：常驻同步 / 备份", StartupAdvice.Careful),
        new(new[] { "nutstore", "坚果云" }, "坚果云同步盘：开机自动同步", StartupAdvice.Careful),
        new(new[] { "thunder", "迅雷", "xunlei" }, "迅雷：开机常驻下载 / 云盘，禁了不影响手动打开下载", StartupAdvice.CanDisable),
        new(new[] { "dropbox", "google drive", "googledrive", "megasync" }, "云盘同步客户端：开机自动同步文件", StartupAdvice.Careful),
        new(new[] { "weiyun", "微云" }, "腾讯微云同步客户端", StartupAdvice.Careful),

        // —— 聊天 / 会议：可禁（不影响手动打开） ——
        new(new[] { "wechat", "weixin", "微信" }, "微信：开机自动登录并常驻，禁了手动打开照样用", StartupAdvice.CanDisable),
        new(new[] { "qq.exe", "tencent qq", "qqnt" }, "QQ：开机自动登录并常驻，禁了手动打开照样用", StartupAdvice.CanDisable),
        new(new[] { "dingtalk", "钉钉" }, "钉钉：开机常驻（消息提醒），禁了手动打开照样用", StartupAdvice.CanDisable),
        new(new[] { "feishu", "lark", "飞书" }, "飞书：开机常驻（消息提醒），禁了手动打开照样用", StartupAdvice.CanDisable),
        new(new[] { "wework", "企业微信" }, "企业微信：开机常驻（消息提醒）", StartupAdvice.CanDisable),
        new(new[] { "wemeet", "腾讯会议" }, "腾讯会议：开机常驻，禁了开会前手动打开", StartupAdvice.CanDisable),
        new(new[] { "teams" }, "Microsoft Teams：开机常驻（消息提醒 / 会议）", StartupAdvice.CanDisable),
        new(new[] { "zoom" }, "Zoom 会议客户端：开机常驻", StartupAdvice.CanDisable),
        new(new[] { "slack" }, "Slack：开机常驻（消息提醒）", StartupAdvice.CanDisable),
        new(new[] { "telegram" }, "Telegram：开机常驻（消息提醒）", StartupAdvice.CanDisable),
        new(new[] { "discord" }, "Discord：开机常驻（语音 / 消息）", StartupAdvice.CanDisable),

        // —— 影音 / 游戏 ——
        new(new[] { "steam" }, "Steam：开机自启（自动更新游戏、好友在线）", StartupAdvice.CanDisable),
        new(new[] { "epicgameslauncher", "epic games" }, "Epic 游戏商城启动器自启", StartupAdvice.CanDisable),
        new(new[] { "wegame", "battle.net", "ubisoft", "ea app", "origin", "gog galaxy" }, "游戏平台启动器自启，玩游戏时手动开即可", StartupAdvice.CanDisable),
        new(new[] { "spotify" }, "Spotify：开机自启并常驻", StartupAdvice.CanDisable),
        new(new[] { "cloudmusic", "netease", "网易云音乐" }, "网易云音乐：开机自启", StartupAdvice.CanDisable),
        new(new[] { "qqmusic", "qq音乐" }, "QQ 音乐：开机自启", StartupAdvice.CanDisable),
        new(new[] { "potplayer", "vlc" }, "播放器自启（一般是上次退出时留的），可禁", StartupAdvice.CanDisable),
        new(new[] { "mumu", "ldplayer", "bluestacks", "nox" }, "安卓模拟器：开机拉起模拟器服务，很吃内存", StartupAdvice.CanDisable),

        // —— 远程控制 ——
        new(new[] { "sunloginclient", "向日葵", "oray" }, "向日葵远程控制：开机常驻，方便别人/自己远程连进来；不需要远程可禁", StartupAdvice.Careful),
        new(new[] { "todesk" }, "ToDesk 远程控制：开机常驻；不需要远程可禁", StartupAdvice.Careful),
        new(new[] { "anydesk", "teamviewer" }, "远程控制软件常驻服务；不需要远程可禁", StartupAdvice.Careful),

        // —— 下载 / 备份 / 手机助手 / 语音：可禁 ——
        new(new[] { "idm", "internet download manager", "bitcomet", "比特彗星" }, "下载工具的常驻组件 / 浏览器接管，禁了不影响手动下载", StartupAdvice.CanDisable),
        new(new[] { "quark", "夸克" }, "网盘 / 下载客户端的常驻组件，禁了手动打开照样用", StartupAdvice.CanDisable),
        new(new[] { "aomei", "傲梅", "easeus", "acronis", "diskgenius", "ghost" }, "备份 / 分区工具的常驻服务，平时不备份就禁掉", StartupAdvice.CanDisable),
        new(new[] { "hisuite", "手机助手", "mobileservice", "adb" }, "手机助手 / adb 常驻服务，不刷机调试就禁掉", StartupAdvice.CanDisable),
        new(new[] { "iflytek", "讯飞" }, "语音助手 / 听写组件的自启，用到时手动开", StartupAdvice.CanDisable),

        // —— 厂商目录：装在哪个盘都能认出来（命令里带完整路径） ——
        new(new[] { @"\tencent\", @"\tencent files\", "tencent" }, "腾讯系程序（QQ / 微信 / 腾讯会议 / 微信开发者工具等）的常驻或更新组件，禁了手动打开照样用", StartupAdvice.CanDisable),
        new(new[] { @"\bytedance\", @"\douyin\", "抖音", "剪映", "capcut" }, "字节系客户端 / 剪映的常驻或更新组件，禁了手动开照样用", StartupAdvice.CanDisable),
        new(new[] { @"\alibaba\", @"\taobao\", "千牛", "阿里旺旺", "taobao" }, "阿里系客户端（旺旺 / 千牛等）常驻，禁了手动打开照样用", StartupAdvice.CanDisable),
        new(new[] { @"\baidu\", "baidusd" }, "百度系客户端的常驻 / 升级组件，禁了手动打开照样用", StartupAdvice.CanDisable),
        new(new[] { @"\kingsoft\wps\", "wpscloud", "wps" }, "WPS 云文档 / 稻壳组件常驻，禁了不影响本地编辑", StartupAdvice.CanDisable),
        new(new[] { @"\sogou\", "sogouinput" }, "搜狗系组件常驻（输入法相关请别禁，见「输入法」那条）", StartupAdvice.Careful),

        // —— 升级器 / 助手 / 推广：可禁 ——
        new(new[] { "jusched", "java update", "sunjava" }, "Java 更新检查器，禁了不影响已装的 Java 程序", StartupAdvice.CanDisable),
        new(new[] { "adobe gc", "creative cloud", "acrobat", "adobearm" }, "Adobe 正版校验 / Creative Cloud 常驻，禁了不影响已装的 PS/PR 本体", StartupAdvice.CanDisable),
        new(new[] { "officeclicktorun", "officec2r" }, "Office 即点即用更新服务，禁了 Office 照用，只是不再自动更新", StartupAdvice.CanDisable),
        new(new[] { "msedge", @"\edge\" }, "Microsoft Edge 预加载（--no-startup-window，提前把内核读进内存让开浏览器更快），禁了只是首次开 Edge 慢一点", StartupAdvice.CanDisable),
        new(new[] { "update", "updater", "升级", "updatecheck" }, "升级 / 更新检查器：只是帮你查新版本，禁了不影响软件本体使用", StartupAdvice.CanDisable),
        new(new[] { "sysceo", "drvceo", "驱动总裁", "drivergenius", "驱动精灵", "驱动人生" }, "第三方驱动安装器 / 推广组件，装完驱动就没必要开机跑", StartupAdvice.CanDisable),
        new(new[] { "xiaobai", "小白一键重装" }, "一键重装系统的辅助工具自启，平时用不到", StartupAdvice.CanDisable),
        new(new[] { "cloud", "helper", "assist", "助手", "promote", "advert" }, "厂商助手 / 推广组件（多为常驻推送），一般可以禁用", StartupAdvice.CanDisable),

        // —— 第三方服务（扫描时已排除 Microsoft 自家服务，这里只覆盖常见的第三方常驻） ——
        new(new[] { "mysql", "mariadb" }, "MySQL / MariaDB 数据库服务：自动随开机启动，平时不连数据库可以改成手动", StartupAdvice.Careful),
        new(new[] { "postgresql", "postgres" }, "PostgreSQL 数据库服务：随开机启动，用不到时改成手动启动更省内存", StartupAdvice.Careful),
        new(new[] { "mongodb" }, "MongoDB 数据库服务：随开机启动，不开发时可禁用", StartupAdvice.CanDisable),
        new(new[] { "redis" }, "Redis 缓存服务：随开机启动，不开发时可禁用", StartupAdvice.CanDisable),
        new(new[] { "sqlserver", "sqlbrowser" }, "SQL Server 数据库 / 浏览器服务：随开机启动，用不到时禁用", StartupAdvice.Careful),
        new(new[] { "oracle" }, "Oracle 数据库相关服务：随开机启动，很吃内存，不用时禁用", StartupAdvice.Careful),
        new(new[] { "clash", "v2ray", "xray", "sing-box", "singbox", "mihomo" }, "代理 / 网络转发服务的常驻（TUN 模式要它才能全局代理），不需要时再禁用", StartupAdvice.Careful),
        new(new[] { "tailscale", "zerotier" }, "虚拟组网服务（异地访问内网用），不用异地访问可禁用", StartupAdvice.Careful),
        new(new[] { "nats", "rabbitmq", "kafka", "zookeeper", "elasticsearch" }, "中间件 / 消息队列服务：随开机启动，不开发时可禁用", StartupAdvice.CanDisable),
        new(new[] { "adguard", "pi-hole", "pihole" }, "广告拦截 DNS 服务的常驻，禁用后系统 DNS 会回到默认", StartupAdvice.Careful),
        new(new[] { "flexnet", "sentinel", "hasp", "elise" }, "软件授权（加密狗 / 许可）服务：禁了对应商业软件会提示未授权，谨慎", StartupAdvice.Careful),
        new(new[] { "vnc", "radmin" }, "远程桌面 / 远程控制服务：不需要远程访问时禁用更安全", StartupAdvice.CanDisable),
    };

    /// <summary>给一个自启项算出「功能说明」和「建议」。</summary>
    public static (string summary, StartupAdvice advice) Describe(StartupItem item)
    {
        // 系统关键组件（登录外壳等）：本工具不给禁用，说明写清楚是什么、为什么不许动
        if (item.Protected)
            return ($"系统关键组件：{item.Detail}。{item.ProtectedReason}，本工具只展示不改动", StartupAdvice.Keep);

        var exe = StartupItems.TargetExe(item);
        var exeName = string.IsNullOrEmpty(exe) ? "" : Path.GetFileName(exe).ToLowerInvariant();
        var vendor = VendorOf(exe).ToLowerInvariant();
        // 名字 + 命令行（含完整路径，D 盘的也在这里） + exe 文件名 + 厂商目录名 + 服务名/触发说明
        var hay = (item.Name + " " + item.Command + " " + exeName + " " + vendor + " " +
                   item.ServiceName + " " + item.Detail).ToLowerInvariant();

        // 1) 目标不存在 → 死链，直接说清楚（COM 处理器 / 邮件动作没有 exe，不能当死链）
        if (!string.IsNullOrEmpty(exe) && !File.Exists(exe) && !Directory.Exists(exe)
            && !item.Command.StartsWith("（非可执行文件动作", StringComparison.Ordinal))
            return ("指向的程序已不存在（卸载残留的死链），禁用或删除都没有影响", StartupAdvice.Broken);

        // 非可执行文件动作的计划任务：没有 exe 可查，别误报成死链
        if (item.Command.StartsWith("（非可执行文件动作", StringComparison.Ordinal))
            return ("计划任务的动作不是普通 exe（COM 处理器 / 邮件等），由系统组件执行；" +
                    "不需要它时可以在「计划任务」里禁用", StartupAdvice.Careful);

        // 2) 内置知识库
        foreach (var r in Rules)
            foreach (var k in r.Keys)
                if (hay.Contains(k, StringComparison.OrdinalIgnoreCase))
                    return (r.Summary, r.Advice);

        // 3) Windows 自带的计划任务：多数是维护/遥测/应用更新，禁之前想清楚是哪一类
        if (item.Source == StartupSource.ScheduledTask && item.TaskName.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase))
            return ($"Windows 自带的计划任务（{item.Detail}）：多为系统维护、遥测上报或商店应用更新，" +
                    "禁用一般不影响日常使用，但个别会推迟驱动/应用更新", StartupAdvice.Careful);

        // 4) 服务：说明它是什么启动方式，避免"这行到底开没开"
        if (item.Source == StartupSource.Service)
        {
            var ver2 = TryVersionText(exe);
            return ($"第三方后台服务（{item.Detail}）{(ver2 == null ? "" : "：" + ver2)}{Where(exe)}；" +
                    "禁用后该软件的相关功能要手动启动服务才能用", StartupAdvice.Careful);
        }

        // 5) 读 exe 版本信息凑一句（带上所在目录，非系统盘的软件也能看出是谁家的）
        var ver = TryVersionText(exe);
        var where = Where(exe);
        if (ver != null)
            return ($"未收录的第三方程序：{ver}{where}（判断不了用途就先别禁，双击可切换启用状态）", StartupAdvice.Unknown);

        return ($"未能识别这个启动项{where}，禁用前建议先看「命令 / 路径」再决定", StartupAdvice.Unknown);
    }

    public static string AdviceText(StartupAdvice a) => a switch
    {
        StartupAdvice.Keep => "建议保留",
        StartupAdvice.Careful => "看情况",
        StartupAdvice.CanDisable => "可禁用",
        StartupAdvice.Broken => "死链可清",
        _ => "未收录"
    };

    public static string AdviseReason(StartupAdvice a) => a switch
    {
        StartupAdvice.Keep => "禁了可能影响系统功能、硬件驱动、安全防护或中文输入",
        StartupAdvice.Careful => "取决于你还要不要它提供的功能",
        StartupAdvice.CanDisable => "禁了基本不影响软件本体使用，需要时手动打开即可",
        StartupAdvice.Broken => "它指向的程序已经不存在，开机本来也启动不了",
        _ => "没有可靠信息，先看清路径再决定"
    };

    /// <summary>
    /// 从完整路径里取「厂商目录」：Program Files 下的第一层目录名（Tencent、Docker…），
    /// 不在 Program Files 下就取盘根第一层（D:\迅雷云盘\… → 迅雷云盘）。
    /// 这样装在 D/E 盘的软件也能按厂商命中知识库，或至少在说明里标出是谁家的。
    /// </summary>
    private static string VendorOf(string exe)
    {
        if (string.IsNullOrWhiteSpace(exe)) return "";
        var parts = exe.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return "";
        for (var i = 0; i < parts.Length - 1; i++)
        {
            var p = parts[i];
            if (p.Equals("Program Files", StringComparison.OrdinalIgnoreCase)
                || p.Equals("Program Files (x86)", StringComparison.OrdinalIgnoreCase)
                || p.Equals("Programs", StringComparison.OrdinalIgnoreCase)
                || p.Equals("Apps", StringComparison.OrdinalIgnoreCase))
                return parts[i + 1];
        }
        // C:\Windows\system32\x.exe 这类系统路径不当作厂商
        if (parts.Length > 1 && !parts[0].Equals("Windows", StringComparison.OrdinalIgnoreCase)) return parts[1];
        return "";
    }

    /// <summary>说明里附一句「（D:\Program Files\Tencent）」，让人知道这个程序装在哪、是谁的。</summary>
    private static string Where(string exe)
    {
        if (string.IsNullOrWhiteSpace(exe)) return "";
        try
        {
            var dir = Directory.Exists(exe) ? exe : Path.GetDirectoryName(exe);
            if (string.IsNullOrEmpty(dir)) return "";
            if (dir.Length > 48) dir = dir.Substring(0, 3) + "…" + dir.Substring(dir.Length - 42);
            return $"（位于 {dir}）";
        }
        catch { return ""; }
    }

    private static string TryVersionText(string exe)
    {
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return null;
        try
        {
            var vi = FileVersionInfo.GetVersionInfo(exe);
            var desc = (vi.FileDescription ?? "").Trim();
            var product = (vi.ProductName ?? "").Trim();
            var company = (vi.CompanyName ?? "").Trim();
            var name = desc.Length > 0 ? desc : product;
            if (name.Length == 0 && company.Length == 0) return null;
            if (name.Length > 0 && company.Length > 0 && !name.Contains(company, StringComparison.OrdinalIgnoreCase))
                return company + " · " + name;
            return name.Length > 0 ? name : company;
        }
        catch { return null; }
    }
}
