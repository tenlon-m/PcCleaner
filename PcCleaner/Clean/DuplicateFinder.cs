using System.Security.Cryptography;
using PcCleaner.Core;

namespace PcCleaner.Clean;

public sealed class DuplicateFile
{
    public string Path { get; set; } = string.Empty;
    public long Size { get; set; }
    public DateTime Modified { get; set; }
    public bool IsOriginal { get; set; }
}

public sealed class DuplicateGroup
{
    public string Fingerprint { get; set; } = string.Empty;
    public long Size { get; set; }
    public List<DuplicateFile> Files { get; } = new();

    public string Name => Files.Count > 0 ? System.IO.Path.GetFileName(Files[0].Path) : "(同名文件)";
    public long Wasted => Size * Math.Max(0, Files.Count - 1);
}

/// <summary>
/// 重复文件查找：先按大小分组，再比对文件头，最后整文件哈希确认。
/// 只有三步都一致才算重复，避免把同名不同内容的文件误判。
/// </summary>
public sealed class DuplicateFinder
{
    private const int HeadBytes = 64 * 1024;
    private const int MaxFiles = 300000;

    public Task<List<DuplicateGroup>> ScanAsync(IEnumerable<string> roots, long minSize,
        IProgress<string> progress, CancellationToken ct)
        => Task.Run(() => ScanCore(roots, minSize, progress, ct), ct);

    private List<DuplicateGroup> ScanCore(IEnumerable<string> roots, long minSize,
        IProgress<string> progress, CancellationToken ct)
    {
        var bySize = new Dictionary<long, List<FileInfo>>();
        int scanned = 0;

        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            progress?.Report("正在收集文件：" + root);
            foreach (var file in PathUtil.SafeEnumerateFiles(root, ct))
            {
                ct.ThrowIfCancellationRequested();
                if (++scanned > MaxFiles) break;
                if (scanned % 2000 == 0) progress?.Report($"已收集 {scanned} 个文件，当前：{root}");

                try
                {
                    var fi = new FileInfo(file);
                    if (!fi.Exists || fi.Length < minSize) continue;
                    if (fi.Attributes.HasFlag(FileAttributes.System)) continue;
                    if (!bySize.TryGetValue(fi.Length, out var bucket))
                        bySize[fi.Length] = bucket = new List<FileInfo>();
                    bucket.Add(fi);
                }
                catch { }
            }
        }

        var candidates = bySize.Where(kv => kv.Value.Count > 1).ToList();
        progress?.Report($"大小相同的候选：{candidates.Sum(c => c.Value.Count)} 个文件，开始比对内容…");

        var groups = new List<DuplicateGroup>();
        int index = 0;
        foreach (var (size, files) in candidates)
        {
            ct.ThrowIfCancellationRequested();
            index++;

            // 第二步：文件头哈希
            var byHead = new Dictionary<string, List<FileInfo>>();
            foreach (var fi in files)
            {
                ct.ThrowIfCancellationRequested();
                var head = HashHead(fi.FullName);
                if (head == null) continue;
                if (!byHead.TryGetValue(head, out var list)) byHead[head] = list = new List<FileInfo>();
                list.Add(fi);
            }

            foreach (var (_, headSame) in byHead.Where(kv => kv.Value.Count > 1))
            {
                ct.ThrowIfCancellationRequested();

                // 第三步：整文件哈希（只有头部相同才做，控制耗时）
                var byFull = new Dictionary<string, List<FileInfo>>();
                foreach (var fi in headSame)
                {
                    ct.ThrowIfCancellationRequested();
                    var full = HashFull(fi.FullName);
                    if (full == null) continue;
                    if (!byFull.TryGetValue(full, out var list)) byFull[full] = list = new List<FileInfo>();
                    list.Add(fi);
                }

                foreach (var (hash, same) in byFull.Where(kv => kv.Value.Count > 1))
                {
                    var group = new DuplicateGroup { Fingerprint = hash, Size = size };
                    var ordered = same.OrderBy(f => f.LastWriteTime).ToList();
                    for (int i = 0; i < ordered.Count; i++)
                    {
                        group.Files.Add(new DuplicateFile
                        {
                            Path = ordered[i].FullName,
                            Size = ordered[i].Length,
                            Modified = ordered[i].LastWriteTime,
                            IsOriginal = i == 0
                        });
                    }
                    groups.Add(group);
                }
            }

            if (index % 20 == 0)
                progress?.Report($"已比对 {index}/{candidates.Count} 组，发现 {groups.Count} 组重复（可释放 {Fmt.Size(groups.Sum(g => g.Wasted))}）");
        }

        progress?.Report($"完成：{groups.Count} 组重复，可释放 {Fmt.Size(groups.Sum(g => g.Wasted))}");
        return groups.OrderByDescending(g => g.Wasted).ToList();
    }

    private static string HashHead(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, HeadBytes);
            var buffer = new byte[HeadBytes];
            int read = fs.Read(buffer, 0, buffer.Length);
            return Convert.ToHexString(MD5.HashData(buffer.AsSpan(0, read)));
        }
        catch { return null; }
    }

    private static string HashFull(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
            using var md5 = MD5.Create();
            return Convert.ToHexString(md5.ComputeHash(fs));
        }
        catch { return null; }
    }
}
