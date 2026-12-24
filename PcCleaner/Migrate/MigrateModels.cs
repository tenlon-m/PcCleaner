using System.Text.Json;
using PcCleaner.Core;

namespace PcCleaner.Migrate;

public enum ItemKind
{
    /// <summary>绿色免安装程序（无注册表）</summary>
    GreenApp = 0,
    /// <summary>正规安装版软件（写注册表）</summary>
    InstalledApp = 1,
    /// <summary>普通资料文件夹（视频/压缩包/数据）</summary>
    Data = 2,
    /// <summary>单个大文件</summary>
    File = 3
}

public sealed class MigrateItem
{
    public string Path { get; set; } = string.Empty;
    public bool IsFolder { get; set; }
    public long Size { get; set; }
    public DateTime LastWriteTime { get; set; }
    public ItemKind Kind { get; set; }
    public string AppName { get; set; }
    public string Reason { get; set; } = string.Empty;
    public GuardLevel Guard { get; set; }

    public string Name
    {
        get
        {
            try { return IsFolder ? new DirectoryInfo(Path).Name : System.IO.Path.GetFileName(Path); }
            catch { return Path; }
        }
    }

    public string KindText => Kind switch
    {
        ItemKind.GreenApp => "绿色软件",
        ItemKind.InstalledApp => "安装版软件",
        ItemKind.Data => "资料文件夹",
        ItemKind.File => "大文件",
        _ => "未知"
    };
}

public sealed class MigrateOptions
{
    public string TargetRoot { get; set; } = @"D:\Soft";
    public bool StrictHash { get; set; }
    public bool CreateShortcut { get; set; } = true;
    public bool CreateJunctionForData { get; set; } = true;
    /// <summary>高级模式：迁移后尝试替换注册表里的旧路径（实验性）</summary>
    public bool AdvancedRegistry { get; set; }
}

public sealed class MigrateProgress
{
    public string Phase { get; set; } = string.Empty;
    public string CurrentFile { get; set; } = string.Empty;
    public long BytesDone { get; set; }
    public long BytesTotal { get; set; }
    public double Speed { get; set; }
    public int FilesDone { get; set; }
    public int FilesTotal { get; set; }
    /// <summary>≥0 时优先用它当百分比（校验阶段按文件数算，字节数早已满）。</summary>
    public int PercentForce { get; set; } = -1;

    public int Percent => PercentForce >= 0
        ? Math.Min(100, PercentForce)
        : (BytesTotal <= 0 ? 0 : (int)Math.Min(100, BytesDone * 100 / BytesTotal));
}

public sealed class MigrationRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public bool IsFolder { get; set; }
    public string KindText { get; set; } = string.Empty;
    public string SourcePath { get; set; } = string.Empty;
    public string TargetPath { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public bool JunctionCreated { get; set; }
    public string ShortcutPath { get; set; }
    public string RegBackupPath { get; set; }
    /// <summary>高级模式实际改写了多少处注册表值（0 表示没找到可改的值）。</summary>
    public int RegChanges { get; set; }
    /// <summary>Active / RolledBack</summary>
    public string Status { get; set; } = "Active";
    public long Size { get; set; }
    public string Error { get; set; }
}

/// <summary>迁移记录（支持一键回滚）。</summary>
public sealed class MigrationStore
{
    public List<MigrationRecord> Records { get; set; } = new();

    private static string FilePath => System.IO.Path.Combine(AppConfig.Dir, "migrations.json");

    private static readonly JsonSerializerOptions Opts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static MigrationStore Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<MigrationStore>(File.ReadAllText(FilePath), Opts) ?? new MigrationStore();
        }
        catch (Exception ex) { Log.Warn("读取迁移记录失败：" + ex.Message); }
        return new MigrationStore();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(AppConfig.Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Opts));
        }
        catch (Exception ex) { Log.Error("保存迁移记录失败", ex); }
    }

    public void Add(MigrationRecord record)
    {
        Records.Insert(0, record);
        Save();
    }

    public void Update(MigrationRecord record) => Save();

    /// <summary>按 Id 更新磁盘上记录的状态（回滚等操作后调用）。</summary>
    public static void MarkStatus(string id, string status)
    {
        var store = Load();
        var rec = store.Records.FirstOrDefault(r => r.Id == id);
        if (rec == null) return;
        rec.Status = status;
        store.Save();
    }
}
