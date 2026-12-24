namespace PcCleaner.Core;

public enum GuardLevel
{
    Allow = 0,
    Warn = 1,
    Block = 2
}

/// <summary>
/// 系统目录保护：决定某个路径能否被迁移 / 删除。
/// Block 级别的一律拒绝；Warn 级别需要用户再确认一次（多为已安装软件目录）。
/// </summary>
public static class PathGuard
{
    private static readonly string Windows = PathUtil.Norm(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
    private static readonly string ProgramFiles = PathUtil.Norm(Env("ProgramFiles", @"C:\Program Files"));
    private static readonly string ProgramFilesX86 = PathUtil.Norm(Env("ProgramFiles(x86)", @"C:\Program Files (x86)"));
    private static readonly string ProgramData = PathUtil.Norm(Env("ProgramData", @"C:\ProgramData"));
    private static readonly string Users = ResolveUsersRoot();

    private static readonly string[] HardBlockRoots =
    {
        @"C:\$Recycle.Bin",
        @"C:\System Volume Information",
        @"C:\Recovery",
        @"C:\Boot",
        @"C:\PerfLogs",
        @"C:\config.msi"
    };

    private static string Env(string name, string fallback)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? fallback : value;
    }

    private static string ResolveUsersRoot()
    {
        try
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var parent = Path.GetDirectoryName(profile.TrimEnd('\\'));
            if (!string.IsNullOrEmpty(parent)) return PathUtil.Norm(parent);
        }
        catch { }
        return PathUtil.Norm(@"C:\Users");
    }

    /// <summary>迁移风险评估。</summary>
    public static GuardLevel CheckMigration(string path) => CheckMigration(path, out _);

    /// <summary>迁移风险评估，并给出“为什么”给人看。</summary>
    public static GuardLevel CheckMigration(string path, out string reason)
    {
        var p = PathUtil.Norm(path);

        // 第一层：结构性禁止（Windows / AppData\Roaming / 分区根 / 已知文件夹顶层 / 共享组件）
        var structural = CheckStructural(p, out reason);
        if (structural == GuardLevel.Block) return GuardLevel.Block;

        // 第二层：系统组件（已知系统目录 + 系统服务映像所在目录）——服务按固定路径启动，搬走就起不来
        if (SystemGuards.TryBlock(p, out var sysWhy))
        {
            reason = "系统组件，禁止迁移：" + sysWhy;
            return GuardLevel.Block;
        }

        // 第三层：已安装软件常见目录，允许但要强提示
        if (PathUtil.IsUnder(p, ProgramFiles) || PathUtil.IsUnder(p, ProgramFilesX86) || PathUtil.IsUnder(p, ProgramData))
        {
            reason = SystemGuards.DescribeRef(p) ??
                     "位于 Program Files / ProgramData：安装版软件的修复、升级会往 C 盘写回";
            return GuardLevel.Warn;
        }

        // 第四层：AppData\Local 下的软件数据，允许但强提示
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData) && PathUtil.IsUnder(p, localAppData))
        {
            reason = SystemGuards.DescribeRef(p) ??
                     "位于 AppData\\Local（程序数据，部分软件会按固定路径重建）";
            return GuardLevel.Warn;
        }

        reason = SystemGuards.DescribeRef(p);
        return GuardLevel.Allow;
    }

    /// <summary>
    /// 结构性禁止：跟"这是什么目录"无关，纯路径规则就一定不能迁移（Windows、AppData\Roaming、用户主目录、
    /// 桌面/文档这类已知文件夹顶层、Common Files / WindowsApps）。扫描时这类目录根本不会进列表。
    /// </summary>
    public static bool IsStructuralBlock(string path) => CheckStructural(PathUtil.Norm(path), out _) == GuardLevel.Block;

    private static GuardLevel CheckStructural(string p, out string reason)
    {
        reason = null;
        if (string.IsNullOrWhiteSpace(p)) { reason = "路径为空"; return GuardLevel.Block; }

        if (PathUtil.IsDriveRoot(p)) { reason = "分区根目录不允许整体迁移"; return GuardLevel.Block; }

        if (PathUtil.IsUnder(p, Windows))
        {
            reason = "Windows 系统目录不允许迁移";
            return GuardLevel.Block;
        }

        foreach (var r in HardBlockRoots)
        {
            if (PathUtil.IsUnder(p, r)) { reason = "系统保留目录（回收站 / 卷影 / 启动 / 转储）"; return GuardLevel.Block; }
        }

        var profile = Path.Combine(Users, Environment.UserName);
        var roaming = Path.Combine(profile, "AppData", "Roaming");

        // AppData\Roaming 整棵目录不允许迁移
        if (PathUtil.IsUnder(p, roaming) || PathUtil.IsUnder(roaming, p))
        {
            reason = "AppData\\Roaming（程序配置目录，迁移后程序会找不到配置）";
            return GuardLevel.Block;
        }

        // AppData 本身也不让迁（里面全是程序的配置与缓存，且含系统联结）
        var appData = Path.Combine(profile, "AppData");
        if (string.Equals(p, PathUtil.Norm(appData), StringComparison.OrdinalIgnoreCase))
        {
            reason = "AppData 是全部程序的配置/缓存根目录，不允许整体迁移（请迁它的子目录）";
            return GuardLevel.Block;
        }

        // 用户主目录本身、桌面/文档/下载 顶层不允许整体迁移
        if (string.Equals(p, PathUtil.Norm(profile), StringComparison.OrdinalIgnoreCase))
        {
            reason = "用户主目录不允许整体迁移";
            return GuardLevel.Block;
        }
        foreach (var special in new[] { "Desktop", "Documents", "Downloads", "Pictures", "Music", "Videos" })
        {
            var full = PathUtil.Norm(Path.Combine(profile, special));
            if (string.Equals(p, full, StringComparison.OrdinalIgnoreCase))
            {
                reason = $"系统已知文件夹（{special}）顶层不允许整体迁移";
                return GuardLevel.Block;
            }
        }

        if (string.Equals(p, ProgramFiles, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p, ProgramFilesX86, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p, ProgramData, StringComparison.OrdinalIgnoreCase) ||
            PathUtil.IsUnder(p, Path.Combine(ProgramFiles, "Common Files")) ||
            PathUtil.IsUnder(p, Path.Combine(ProgramFilesX86, "Common Files")) ||
            PathUtil.IsUnder(p, Path.Combine(ProgramFiles, "WindowsApps")))
        {
            reason = "系统共享组件目录（Common Files / WindowsApps）";
            return GuardLevel.Block;
        }

        return GuardLevel.Allow;
    }

    /// <summary>删除类操作（清理）的保护判断。</summary>
    public static bool IsDeleteBlocked(string path)
    {
        var p = PathUtil.Norm(path);
        if (string.IsNullOrWhiteSpace(p) || PathUtil.IsDriveRoot(p)) return true;
        if (PathUtil.IsUnder(p, Windows)) return true;
        foreach (var r in HardBlockRoots)
            if (PathUtil.IsUnder(p, r)) return true;
        if (PathUtil.IsUnder(p, Users)) return true; // 用户目录绝不做目录级删除
        return false;
    }

    public static string LevelText(GuardLevel level) => level switch
    {
        GuardLevel.Block => "受保护（禁止迁移）",
        GuardLevel.Warn => "需谨慎确认",
        _ => "可迁移"
    };

    /// <summary>管理员也删不掉的系统日志目录：文件属主是 SYSTEM，ACL 只给 SYSTEM 完全控制、Users 只读，
    /// 管理员组连 DELETE 权限都没有，强行删除要先改属主改 ACL（会破坏系统保护），所以直接不计入、不尝试。</summary>
    private static readonly string[] AdminUndeletableDirs =
    {
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Logs", "waasmedic")
    };

    /// <summary>内核/系统独占、删也删不掉的单文件（如内存转储栈文件，被内核句柄占着）。</summary>
    private static readonly string[] AdminUndeletableFiles =
    {
        @"%SystemDrive%\DumpStack.log.tmp"
    };

    public static bool IsAdminUndeletable(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        foreach (var d in AdminUndeletableDirs)
            if (PathUtil.IsUnder(path, d)) return true;
        var norm = PathUtil.Norm(path);
        foreach (var f in AdminUndeletableFiles)
        {
            var x = PathUtil.Norm(Environment.ExpandEnvironmentVariables(f));
            if (string.Equals(norm, x, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
