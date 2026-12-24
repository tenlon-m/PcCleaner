using PcCleaner.Core;

namespace PcCleaner.Migrate;

public sealed class LinkInfo
{
    public string Path { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
    public bool TargetExists { get; set; }
    /// <summary>来源分类（本程序创建 / 用户自建 / 系统内置）。</summary>
    public LinkKind Kind { get; set; } = LinkKind.UserCreated;
    /// <summary>目标目录大小（按需计算，未算时为 null）。</summary>
    public long? Size { get; set; }

    public string StatusText => TargetExists ? "正常" : "目标丢失（无效联结）";
    public string KindText => LinkGuard.KindText(Kind);
    public string SizeText => Size.HasValue ? Fmt.Size(Size.Value) : "—";
    public bool CanDelete => Kind != LinkKind.SystemBuiltin;
}

public sealed class LinkScanProgress
{
    public string CurrentDir { get; set; } = string.Empty;
    public int DirsScanned { get; set; }
    public int Found { get; set; }
    public bool Done { get; set; }
}

/// <summary>联结管理：列出、校验、清理迁移留下的目录联结。</summary>
public static class LinkInspector
{
    private static readonly string[] SkipDirs =
    {
        // C:\Windows 里全是系统自己的东西，扫它既慢又没有可管理的联结（真列出来也是只读）
        @"C:\Windows", @"C:\$Recycle.Bin", @"C:\System Volume Information", @"C:\Recovery", @"C:\PerfLogs"
    };

    /// <summary>
    /// 扫描联结。每发现一个就通过 onFound 立即回调（界面可边扫边显示），
    /// 并周期性通过 progress 汇报"正在扫哪个目录 / 已扫目录数 / 已发现数"。
    /// 不再在扫描阶段统计目标大小——像 C:\Documents and Settings 这种指向 C:\Users 的联结
    /// 会把整个用户目录遍历一遍，是过去"一直转圈没反应"的主因。
    /// </summary>
    public static List<LinkInfo> Scan(string root, int maxDepth, CancellationToken ct,
        IProgress<LinkScanProgress> progress = null, Action<LinkInfo> onFound = null,
        ICollection<string> programLinkPaths = null)
    {
        var result = new List<LinkInfo>();
        if (!Directory.Exists(root)) return result;

        int dirsScanned = 0;
        var prog = new LinkScanProgress();

        void Walk(string dir, int depth)
        {
            ct.ThrowIfCancellationRequested();
            IEnumerable<string> subs;
            try { subs = Directory.GetDirectories(dir); } catch { return; }

            dirsScanned++;
            if (dirsScanned % 25 == 0)
            {
                prog.CurrentDir = dir;
                prog.DirsScanned = dirsScanned;
                prog.Found = result.Count;
                progress?.Report(new LinkScanProgress
                {
                    CurrentDir = dir, DirsScanned = dirsScanned, Found = result.Count
                });
            }

            foreach (var sub in subs)
            {
                ct.ThrowIfCancellationRequested();
                if (SkipDirs.Any(s => PathUtil.IsUnder(sub, s))) continue;

                if (PathUtil.IsReparsePoint(sub))
                {
                    var target = Junction.GetTarget(sub);
                    var info = new LinkInfo
                    {
                        Path = sub,
                        Target = target ?? "(无法解析)",
                        TargetExists = !string.IsNullOrEmpty(target) && Directory.Exists(target),
                        Kind = LinkGuard.Classify(sub, programLinkPaths)
                    };
                    result.Add(info);
                    onFound?.Invoke(info);
                    continue; // 不跟进联结，避免绕圈
                }

                if (depth < maxDepth) Walk(sub, depth + 1);
            }
        }

        Walk(root, 0);
        progress?.Report(new LinkScanProgress
        {
            CurrentDir = root, DirsScanned = dirsScanned, Found = result.Count, Done = true
        });
        return result;
    }
}
