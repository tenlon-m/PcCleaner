namespace PcCleaner.Core;

/// <summary>
/// 用户排除名单：命中的目录/文件「永不清理、永不迁移」。
/// 为什么需要它：清理与瘦身都是按规则批量动手，用户总会有"这个缓存我要留着"（开发机上的 temp、
/// 自己写的日志目录、正在调试的绿色软件目录）。没有排除名单时，只能整类不勾，颗粒度太粗。
///
/// 实现要点：
/// - 名单存在 config.json 的 ExcludePaths 里（一行一个绝对路径）；
/// - 匹配只按"路径前缀 + 目录边界"，不做通配符，避免写成 C:\* 这种东西；
/// - 分区根（C:\）一律拒绝加入，否则一不小心就变成"什么都不清"；
/// - 扫描/清理/迁移/空间分析全部走 <see cref="IsExcluded"/>，而且清理端是第二道闸（防绕过）。
/// </summary>
public static class ExcludeList
{
    private static AppConfig _cfg;
    /// <summary>展示用的原始（长名）路径。</summary>
    private static string[] _roots = Array.Empty<string>();
    /// <summary>匹配用的全部写法：每条根的长名 + 8.3 短名（%TEMP% 在本机就是短名，两种都要认）。</summary>
    private static string[] _forms = Array.Empty<string>();

    /// <summary>配置一加载就绑定，之后名单随 config.json 走（CLI 自检也能生效）。</summary>
    public static void Bind(AppConfig cfg)
    {
        _cfg = cfg;
        Rebuild();
    }

    public static IReadOnlyList<string> Roots => _roots;

    public static int Count => _roots.Length;

    /// <summary>归一化：展开环境变量、取全路径、去掉末尾分隔符（分区根保留）。
    /// 还会把 8.3 短名（ADMINI~1）翻成完整路径——%TEMP% 在本机就是短名，不翻的话
    /// 用户排除的和扫描器报的长路径永远对不上。</summary>
    public static string NormalizePath(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var p = PathUtil.Norm(PathUtil.Expand(raw.Trim().Trim('"')));
        return ToLongPath(p);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathNameW(string shortPath, System.Text.StringBuilder longPath, uint bufferLength);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathNameW(string longPath, System.Text.StringBuilder shortPath, uint bufferLength);

    private static string ToLongPath(string p)
    {
        if (string.IsNullOrEmpty(p) || p.Length > 240) return p;
        try
        {
            if (!File.Exists(p) && !Directory.Exists(p)) return p;
            var sb = new System.Text.StringBuilder(1024);
            uint n = GetLongPathNameW(p, sb, (uint)sb.Capacity);
            return n > 0 && n < sb.Capacity ? sb.ToString() : p;
        }
        catch { return p; }
    }

    private static string ToShortPath(string p)
    {
        if (string.IsNullOrEmpty(p) || p.Length > 240) return p;
        try
        {
            if (!File.Exists(p) && !Directory.Exists(p)) return p;
            var sb = new System.Text.StringBuilder(1024);
            uint n = GetShortPathNameW(p, sb, (uint)sb.Capacity);
            return n > 0 && n < sb.Capacity ? sb.ToString() : p;
        }
        catch { return p; }
    }

    /// <summary>这个路径（或它下面的任何东西）是不是被用户排除了。</summary>
    public static bool IsExcluded(string path)
    {
        if (_forms.Length == 0 || string.IsNullOrEmpty(path)) return false;
        return Hit(_forms, path);
    }

    private static bool Hit(string[] forms, string path)
    {
        foreach (var root in forms)
        {
            if (root.Length == 0) continue;
            if (path.Length < root.Length) continue;
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
            if (path.Length == root.Length) return true;
            var next = path[root.Length];
            // 目录边界：C:\Temp 不能命中 C:\Temp2；分区根（C:\）结尾带分隔符，直接算命中
            if (next == '\\' || next == '/') return true;
        }
        return false;
    }

    /// <summary>排除是否只覆盖了路径的一部分（例如排除 %TEMP%\Chrome，那 Chrome 之外的临时文件照清）。</summary>
    public static bool IsPartiallyCovered(string path)
    {
        if (_forms.Length == 0 || string.IsNullOrEmpty(path)) return false;
        foreach (var root in _forms)
        {
            if (root.Length == 0) continue;
            if (root.StartsWith(path.Length > 0 ? path : "\0", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public static string Explain(string path) =>
        IsExcluded(path) ? "已在排除名单里（永不清理 / 永不迁移）" : "";

    /// <summary>加一条；拒绝分区根与空路径。返回值说明是否真的加进去了。</summary>
    public static bool Add(string path, out string error)
    {
        error = null;
        var p = NormalizePath(path);
        if (string.IsNullOrWhiteSpace(p)) { error = "路径为空"; return false; }
        if (PathUtil.IsDriveRoot(p)) { error = "不允许排除整个分区（会让清理/瘦身对它完全失效）"; return false; }
        if (!Directory.Exists(p) && !File.Exists(p)) { error = "路径不存在：" + p; return false; }
        if (_cfg == null) { error = "配置未加载"; return false; }

        _cfg.ExcludePaths ??= new List<string>();
        if (_cfg.ExcludePaths.Any(x => string.Equals(NormalizePath(x), p, StringComparison.OrdinalIgnoreCase)))
        {
            error = "已经在名单里了";
            return false;
        }
        _cfg.ExcludePaths.Add(p);
        _cfg.Save();
        Rebuild();
        Log.Info("[排除] 已加入排除名单：" + p);
        return true;
    }

    /// <summary>批量加，返回成功条数与失败说明。</summary>
    public static (int added, List<string> errors) AddMany(IEnumerable<string> paths)
    {
        var errors = new List<string>();
        int added = 0;
        foreach (var raw in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (Add(raw, out var err)) added++;
            else if (!string.IsNullOrEmpty(err) && err != "已经在名单里了") errors.Add($"{raw}：{err}");
        }
        return (added, errors);
    }

    public static bool Remove(string path)
    {
        if (_cfg?.ExcludePaths == null) return false;
        var p = NormalizePath(path);
        var removed = _cfg.ExcludePaths.RemoveAll(x => string.Equals(NormalizePath(x), p, StringComparison.OrdinalIgnoreCase));
        if (removed == 0) return false;
        _cfg.Save();
        Rebuild();
        Log.Info("[排除] 已从排除名单移除：" + p);
        return true;
    }

    public static void Clear()
    {
        if (_cfg == null) return;
        _cfg.ExcludePaths = new List<string>();
        _cfg.Save();
        Rebuild();
        Log.Info("[排除] 排除名单已清空");
    }

    private static void Rebuild()
    {
        var list = new List<string>();
        foreach (var raw in _cfg?.ExcludePaths ?? Enumerable.Empty<string>())
        {
            var p = NormalizePath(raw);
            if (string.IsNullOrWhiteSpace(p)) continue;
            if (PathUtil.IsDriveRoot(p)) continue;          // 历史脏数据：分区根不生效
            if (list.Any(x => string.Equals(x, p, StringComparison.OrdinalIgnoreCase))) continue;
            list.Add(p);
        }
        // 长的排前面：更具体的规则先匹配，说明文字也更好读
        _roots = list.OrderByDescending(x => x.Length).ToArray();

        // 每条根再带一个 8.3 短名写法：扫描器给的是长名，但 %TEMP% 这类系统变量本身就是短名，
        // 用户从「添加文件夹」选出来也可能是短名 —— 两种写法都要认，否则排除会静默失效。
        var forms = new List<string>();
        foreach (var r in _roots)
        {
            forms.Add(r);
            var s = ToShortPath(r);
            if (!string.Equals(s, r, StringComparison.OrdinalIgnoreCase)) forms.Add(s);
        }
        _forms = forms.ToArray();
    }
}
