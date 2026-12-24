using PcCleaner.Core;

namespace PcCleaner.Migrate;

/// <summary>联结的来源分类：决定能不能删。</summary>
public enum LinkKind
{
    /// <summary>本程序迁移时创建（有迁移记录，可用回滚恢复）。</summary>
    ProgramCreated = 0,
    /// <summary>用户或第三方软件自己建的。可删，但要二次确认。</summary>
    UserCreated = 1,
    /// <summary>Windows 自带的兼容性别名（如 C:\Documents and Settings → C:\Users），只读、禁止删除。</summary>
    SystemBuiltin = 2
}

/// <summary>
/// 联结安全判定：把系统自带的兼容性联结锁成只读，避免用户误删导致系统组件与老程序找不到路径。
/// 判定分两层——精确名单（已知的 Windows 兼容性别名）+ 属性特征（隐藏+系统+重解析点，且位于系统容器内）。
/// </summary>
public static class LinkGuard
{
    private static readonly string Windows = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
    private static readonly string SystemDrive = Path.GetPathRoot(Windows) ?? @"C:\";
    private static readonly string ProgramData = Env("ProgramData", @"C:\ProgramData");
    private static readonly string LocalAppData = Env("LOCALAPPDATA", string.Empty);
    private static readonly string RoamingAppData = Env("APPDATA", string.Empty);
    private static readonly string UserProfile = Env("USERPROFILE", string.Empty);
    private static readonly string UsersRoot = Path.Combine(SystemDrive, "Users");

    /// <summary>这些位置属于 Windows 自己，里面的联结无论属性如何都视为系统自带（如 Defender 的版本目录、Program Files\Windows NT 的语言别名）。</summary>
    private static readonly string[] SystemOwnedRoots =
    {
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows)),
        Path.Combine(Env("ProgramFiles", @"C:\Program Files"), "Windows NT"),
        Path.Combine(Env("ProgramData", @"C:\ProgramData"), "Microsoft")
    };

    private static string Env(string name, string fallback)
    {
        var v = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(v) ? fallback : v;
    }

    /// <summary>Windows 自带的兼容性别名（XP 时代路径在新系统上的重定向）。</summary>
    private static readonly Lazy<string[]> KnownSystemLinks = new(() =>
    {
        var list = new List<string>
        {
            Path.Combine(SystemDrive, "Documents and Settings"),
            Path.Combine(SystemDrive, "Users", "All Users"),
            Path.Combine(SystemDrive, "Users", "Default User")
        };
        foreach (var name in new[]
                 {
                     "Application Data", "Desktop", "Documents", "Favorites", "PrintHood", "Recent",
                     "SendTo", "Start Menu", "Templates", "「开始」菜单"
                 })
            list.Add(Path.Combine(ProgramData, name));

        if (LocalAppData.Length > 0)
            foreach (var name in new[] { "Application Data", "History", "Temporary Internet Files" })
                list.Add(Path.Combine(LocalAppData, name));

        if (RoamingAppData.Length > 0)
            foreach (var name in new[]
                     {
                         "Local Settings", "My Documents", "My Music", "My Pictures", "My Videos",
                         "Start Menu", "Templates", "Application Data", "Desktop", "Favorites",
                         "Cookies", "NetHood", "PrintHood", "Recent", "SendTo", "「开始」菜单", "「我的文档」"
                     })
                list.Add(Path.Combine(RoamingAppData, name));

        if (UserProfile.Length > 0)
            foreach (var name in new[]
                     {
                         "Application Data", "Cookies", "Local Settings", "My Documents", "My Music",
                         "My Pictures", "My Videos", "NetHood", "PrintHood", "Recent", "SendTo",
                         "Templates", "「开始」菜单", "「我的文档」"
                     })
                list.Add(Path.Combine(UserProfile, name));

        return list.Select(PathUtil.Norm).Where(s => s.Length > 0).ToArray();
    });

    /// <summary>按“本程序记录 → 系统名单/特征 → 用户自建”的顺序分类。</summary>
    public static LinkKind Classify(string path, ICollection<string> programLinkPaths)
    {
        var norm = PathUtil.Norm(path);
        if (programLinkPaths != null)
            foreach (var p in programLinkPaths)
                if (string.Equals(PathUtil.Norm(p), norm, StringComparison.OrdinalIgnoreCase))
                    return LinkKind.ProgramCreated;
        return IsSystemBuiltin(norm) ? LinkKind.SystemBuiltin : LinkKind.UserCreated;
    }

    public static string KindText(LinkKind kind) => kind switch
    {
        LinkKind.ProgramCreated => "本程序创建",
        LinkKind.SystemBuiltin => "系统内置 · 只读",
        _ => "用户自建"
    };

    /// <summary>Windows 自带的兼容性联结：不允许删除。</summary>
    public static bool IsSystemBuiltin(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var norm = PathUtil.Norm(path);
        if (norm.Length == 0) return false;

        foreach (var known in KnownSystemLinks.Value)
            if (string.Equals(norm, known, StringComparison.OrdinalIgnoreCase)) return true;

        // 位置属于 Windows 自己的区域：Defender 版本目录、Program Files\Windows NT 的语言别名、Windows 目录内的一切
        foreach (var root in SystemOwnedRoots)
            if (IsUnder(norm, root)) return true;

        FileAttributes attr;
        try { attr = File.GetAttributes(norm); } catch { return false; }
        if (!attr.HasFlag(FileAttributes.ReparsePoint)) return false;

        // 特征：隐藏 + 系统属性（Windows 建兼容性别名时一定同时设置这两个标记）
        if (!attr.HasFlag(FileAttributes.Hidden) || !attr.HasFlag(FileAttributes.System)) return false;

        // 且位于系统级容器里：用户目录（%USERPROFILE% 根下的 Application Data/Cookies/Recent 等）、AppData、ProgramData、盘根
        if (IsUnder(norm, UsersRoot)) return true;
        if (IsUnder(norm, ProgramData)) return true;
        if (LocalAppData.Length > 0 && IsUnder(norm, LocalAppData)) return true;
        if (RoamingAppData.Length > 0 && IsUnder(norm, RoamingAppData)) return true;
        if (UserProfile.Length > 0 && IsUnder(norm, UserProfile)) return true;
        try
        {
            var parent = Path.GetDirectoryName(norm.TrimEnd('\\'));
            if (!string.IsNullOrEmpty(parent) && PathUtil.IsDriveRoot(parent)) return true;
        }
        catch { }
        return false;
    }

    private static bool IsUnder(string path, string root)
    {
        if (string.IsNullOrWhiteSpace(root)) return false;
        var r = PathUtil.Norm(root);
        if (r.Length == 0) return false;
        var p = path.ToLowerInvariant().Replace('/', '\\');
        r = r.ToLowerInvariant();
        if (!r.EndsWith("\\")) r += "\\";
        return p.StartsWith(r, StringComparison.Ordinal);
    }

    /// <summary>删除前的一道总闸：系统内置一律拒绝，并给出人话原因。</summary>
    public static bool CanDelete(string path, out string reason)
    {
        if (IsSystemBuiltin(path))
        {
            reason = "这是 Windows 自带的兼容性联结（隐藏+系统属性），删掉会让系统组件或老程序找不到原路径。本程序不提供删除，仅可查看。";
            return false;
        }
        reason = null;
        return true;
    }
}
