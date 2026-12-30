namespace PcCleaner.Core;

/// <summary>路径解析、安全遍历、安全删除等公共工具。所有涉及文件系统的公共逻辑都收在这里。</summary>
public static class PathUtil
{
    public static string Expand(string pattern) =>
        string.IsNullOrEmpty(pattern) ? string.Empty : Environment.ExpandEnvironmentVariables(pattern);

    public static string Norm(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        try
        {
            var full = Path.GetFullPath(path);
            if (full.Length > 3) full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return full;
        }
        catch { return path; }
    }

    public static bool IsUnder(string path, string root)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(root)) return false;
        var p = Norm(path).ToLowerInvariant().Replace('/', '\\');
        var r = Norm(root).ToLowerInvariant().Replace('/', '\\');
        if (p.Length == 0 || r.Length == 0) return false;
        if (p == r) return true;
        if (!r.EndsWith("\\")) r += "\\";
        return p.StartsWith(r, StringComparison.Ordinal);
    }

    public static bool IsDriveRoot(string path)
    {
        try
        {
            var n = Norm(path);
            if (n.Length == 2 && n[1] == ':') return true;
            var root = Path.GetPathRoot(n);
            return root != null && string.Equals(Norm(root), n, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>把带通配符的目录模式展开成真实存在的目录列表。</summary>
    public static List<string> ExpandDirs(string pattern)
    {
        var result = new List<string>();
        var expanded = Expand(pattern);
        if (string.IsNullOrWhiteSpace(expanded)) return result;

        string root;
        try { root = Path.GetPathRoot(expanded); } catch { return result; }
        if (string.IsNullOrEmpty(root)) return result;

        var rest = expanded.Substring(root.Length);
        var segments = rest.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        var current = new List<string> { root };

        foreach (var seg in segments)
        {
            var next = new List<string>();
            foreach (var dir in current)
            {
                if (seg.IndexOfAny(new[] { '*', '?' }) >= 0)
                {
                    try { next.AddRange(Directory.GetDirectories(dir, seg)); } catch { }
                }
                else
                {
                    var candidate = Path.Combine(dir, seg);
                    if (Directory.Exists(candidate)) next.Add(candidate);
                }
            }
            current = next;
            if (current.Count == 0) break;
        }

        foreach (var d in current)
            if (Directory.Exists(d)) result.Add(d);
        return result;
    }

    /// <summary>把文件通配模式展开成真实文件列表（如 thumbcache_*.db）。</summary>
    public static List<string> ExpandFiles(string pattern)
    {
        var result = new List<string>();
        var expanded = Expand(pattern);
        if (string.IsNullOrWhiteSpace(expanded)) return result;

        string dirPart, filePart;
        try
        {
            dirPart = Path.GetDirectoryName(expanded);
            filePart = Path.GetFileName(expanded);
        }
        catch { return result; }
        if (string.IsNullOrEmpty(dirPart) || string.IsNullOrEmpty(filePart)) return result;

        if (filePart.IndexOfAny(new[] { '*', '?' }) < 0)
        {
            if (File.Exists(expanded)) result.Add(expanded);
            return result;
        }

        foreach (var dir in ExpandDirs(dirPart))
        {
            try { result.AddRange(Directory.GetFiles(dir, filePart)); } catch { }
        }
        return result;
    }

    /// <summary>解析一条“可能等于目录、也可能是文件通配”的分类路径。</summary>
    public static List<string> ResolveTargets(string pattern)
    {
        var dirs = ExpandDirs(pattern);
        if (dirs.Count > 0) return dirs;
        return ExpandFiles(pattern);
    }

    /// <summary>安全遍历文件：跳过无权限目录、跳过符号链接/联结，避免死循环。</summary>
    public static IEnumerable<string> SafeEnumerateFiles(string root, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(root)) yield break;
        FileAttributes rootAttr;
        try { rootAttr = File.GetAttributes(root); } catch { yield break; }

        if (!rootAttr.HasFlag(FileAttributes.Directory))
        {
            yield return root;
            yield break;
        }

        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();

            string[] files;
            try { files = Directory.GetFiles(dir); } catch { files = Array.Empty<string>(); }
            foreach (var f in files) yield return f;

            string[] dirs;
            try { dirs = Directory.GetDirectories(dir); } catch { dirs = Array.Empty<string>(); }
            foreach (var d in dirs)
            {
                try
                {
                    var attr = File.GetAttributes(d);
                    if (attr.HasFlag(FileAttributes.ReparsePoint)) continue;
                }
                catch { continue; }
                stack.Push(d);
            }
        }
    }

    /// <summary>目录树统计结果：大小、文件数、嵌套联结数、所有子目录、可选的完整文件列表。</summary>
    public sealed class TreeStat
    {
        public long Size;
        public int FileCount;
        /// <summary>目录树内部出现的联结/符号链接数量（不含根目录本身）。</summary>
        public int Links;
        /// <summary>所有子目录（不含根目录），用于复制时把空目录也建出来。</summary>
        public List<string> Dirs = new();
        /// <summary>所有文件（collectFiles=true 时才有），可用于复制与校验，省掉重复遍历。</summary>
        public List<string> FileList = new();
    }

    /// <summary>
    /// 一次遍历同时得到大小 / 文件数 / 嵌套联结数 / 子目录列表（可选带完整文件列表）。
    /// 遇到联结绝不跟进（否则会顺着他盘目录算到天量，也会造成死循环）。
    /// </summary>
    public static TreeStat Measure(string path, CancellationToken ct, bool collectFiles = false)
    {
        var stat = new TreeStat();
        try
        {
            var attr = File.GetAttributes(path);
            if (!attr.HasFlag(FileAttributes.Directory))
            {
                var fi = new FileInfo(path);
                if (fi.Exists)
                {
                    stat.Size = fi.Length;
                    stat.FileCount = 1;
                    if (collectFiles) stat.FileList.Add(path);
                }
                return stat;
            }
        }
        catch { return stat; }

        var stack = new Stack<string>();
        stack.Push(path);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();

            // 用 EnumerateFileSystemInfos 一次枚举同时拿到"名字 + 大小 + 属性"：
            // 以前是 GetFiles + 每个文件 new FileInfo().Length，等于每个文件多一次系统调用，
            // 实测在 QoderCN（4796 个文件）上要 78 秒，换成这个写法是毫秒级。
            IEnumerator<FileSystemInfo> e = null;
            try { e = new DirectoryInfo(dir).EnumerateFileSystemInfos().GetEnumerator(); }
            catch { continue; }
            using (e)
            {
                while (true)
                {
                    FileSystemInfo cur;
                    try
                    {
                        if (!e.MoveNext()) break;
                        cur = e.Current;
                    }
                    catch { break; }   // 枚举中途没权限就停在当前目录，已统计的照样算

                    if (cur is DirectoryInfo di)
                    {
                        bool isLink;
                        try { isLink = di.Attributes.HasFlag(FileAttributes.ReparsePoint); }
                        catch { continue; }
                        if (isLink) { stat.Links++; continue; }
                        stat.Dirs.Add(di.FullName);
                        stack.Push(di.FullName);
                    }
                    else
                    {
                        try
                        {
                            stat.Size += ((FileInfo)cur).Length;
                            stat.FileCount++;
                            if (collectFiles) stat.FileList.Add(cur.FullName);
                        }
                        catch { }
                    }
                }
            }
        }
        return stat;
    }

    /// <summary>统计目录（或单文件）大小，忽略无权限与锁定文件。</summary>
    public static long GetSize(string path, CancellationToken ct) => Measure(path, ct).Size;

    /// <summary>目录树内部的联结/符号链接数量。</summary>
    public static int CountLinks(string path, CancellationToken ct) => Measure(path, ct).Links;

    public static bool IsReparsePoint(string path)
    {
        try { return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint); }
        catch { return false; }
    }

    public static bool DeleteFileSafe(string file, out string error)
    {
        error = null;
        try
        {
            var attr = File.GetAttributes(file);
            if (attr.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(file, attr & ~FileAttributes.ReadOnly);
            File.Delete(file);
            return true;
        }
        catch (UnauthorizedAccessException) { error = "权限不足（系统保护，管理员也不可删）"; return false; }
        catch (IOException) { error = "文件被占用（被其他程序独占）"; return false; }
        catch (Exception ex) { error = ex.GetType().Name + ": " + ex.Message; return false; }
    }

    /// <summary>删除目录树：遇到联结/符号链接只删链接本身，绝不跟进目标目录。</summary>
    public static bool DeleteDirectoryTree(string dir, CancellationToken ct, ref long deletedBytes, out string error)
    {
        error = null;
        try
        {
            if (IsReparsePoint(dir))
            {
                Directory.Delete(dir, false);
                return true;
            }

            foreach (var file in SafeEnumerateFiles(dir, ct).ToList())
            {
                long len = 0;
                try { len = new FileInfo(file).Length; } catch { }
                if (DeleteFileSafe(file, out var e))
                {
                    Interlocked.Add(ref deletedBytes, len);
                }
                else
                {
                    error = $"{file} -> {e}";
                }
            }

            // 自底向上删除空目录
            var dirs = new List<string>();
            var stack = new Stack<string>();
            stack.Push(dir);
            while (stack.Count > 0)
            {
                var d = stack.Pop();
                dirs.Add(d);
                try { foreach (var sub in Directory.GetDirectories(d)) stack.Push(sub); } catch { }
            }
            foreach (var d in dirs.OrderByDescending(x => x.Length))
            {
                try
                {
                    if (IsReparsePoint(d)) continue;
                    if (Directory.Exists(d) && Directory.GetFileSystemEntries(d).Length == 0) Directory.Delete(d, false);
                }
                catch { }
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            return false;
        }
    }
}
