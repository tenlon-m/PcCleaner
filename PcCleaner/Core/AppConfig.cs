using System.Text.Json;
using System.Text.Json.Serialization;

namespace PcCleaner.Core;

public sealed class PopupRule
{
    /// <summary>title / class / process</summary>
    public string Type { get; set; } = "title";
    public string Pattern { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;

    public override string ToString() => $"{TypeText(Type)} · {Pattern}";

    public static string TypeText(string type) => type switch
    {
        "class" => "窗口类名",
        "process" => "进程名",
        _ => "标题关键词"
    };
}

/// <summary>用户配置持久化（%AppData%\PcCleaner\config.json）。</summary>
public sealed class AppConfig
{
    // 迁移
    public string MigrateTarget { get; set; } = @"D:\Soft";
    public long ScanThresholdMB { get; set; } = 500;
    public bool StrictHashVerify { get; set; }
    public bool CreateShortcutForFiles { get; set; } = true;
    public bool AllowAdvancedRegistry { get; set; }

    /// <summary>程序运行时在资源管理器右键菜单里加「解除文件/文件夹占用」这一项。</summary>
    public bool ShellUnlockMenu { get; set; } = true;

    // 托盘
    public bool MinimizeToTray { get; set; } = true;
    public bool CloseToTray { get; set; }
    public bool TrayLowSpaceWarn { get; set; } = true;
    public int LowSpaceWarnGB { get; set; } = 10;

    // 弹窗拦截
    public bool PopupBlockEnabled { get; set; } = true;
    /// <summary>observe 只记录；block 自动关闭</summary>
    public string PopupMode { get; set; } = "observe";
    public List<PopupRule> PopupRules { get; set; } = DefaultPopupRules();
    public bool PopupHeuristicCandidates { get; set; } = true;

    // 划词翻译
    public bool TranslateEnabled { get; set; } = true;
    /// <summary>local-gguf / local-ollama / local-openai / online-mymemory / online-google</summary>
    public string TranslateEngine { get; set; } = "local-gguf";
    public string LocalBaseUrl { get; set; } = "http://127.0.0.1:11434";
    public string LocalModel { get; set; } = "qwen2.5:7b";
    /// <summary>内置本地模型（models 目录里的 .gguf 文件名）；留空自动挑体积最大的那个。</summary>
    public string GgufModel { get; set; } = string.Empty;
    /// <summary>
    /// 用户是否亲手在内置模型下拉里选过模型。为 false 时（默认），
    /// 程序发现目录里有明显更大的模型会自动切过去（v1.6.1：换了新模型不用手动改配置）；
    /// 一旦用户自己选过，就不再自动改，尊重用户的选择。
    /// </summary>
    public bool GgufModelManual { get; set; }
    public string TargetLang { get; set; } = "zh-CN";
    public string Hotkey { get; set; } = "Ctrl+Alt+D";
    public bool MouseMiddleClick { get; set; }
    public int AutoCloseSeconds { get; set; } = 8;
    public bool ClipboardFallback { get; set; } = true;
    /// <summary>取词翻译弹窗的不透明度（百分比，30-100）。</summary>
    public int TranslatePopupOpacity { get; set; } = 100;

    // 记住上次勾选的垃圾分类
    public List<string> JunkCheckedIds { get; set; } = new();

    /// <summary>用户排除名单：命中的路径「永不清理、永不迁移」（见 ExcludeList）。</summary>
    public List<string> ExcludePaths { get; set; } = new();

    // 无障碍接口取不到文字时，用系统自带屏幕 OCR 兜底
    public bool UseScreenOcr { get; set; } = true;

    // P1+ 工具
    public List<string> DuplicateRoots { get; set; } = new();
    public int DuplicateMinSizeMB { get; set; } = 1;

    [JsonIgnore]
    public static string Dir => Log.Dir;

    [JsonIgnore]
    public static string FilePath => Path.Combine(Dir, "config.json");

    public static List<PopupRule> DefaultPopupRules() => new()
    {
        new PopupRule { Type = "title", Pattern = "广告" },
        new PopupRule { Type = "title", Pattern = "推广" },
        new PopupRule { Type = "title", Pattern = "限时优惠" },
        new PopupRule { Type = "title", Pattern = "抽奖" },
        new PopupRule { Type = "title", Pattern = "中奖" },
        new PopupRule { Type = "title", Pattern = "福利" },
    };

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOpts);
                if (cfg != null)
                {
                    cfg.PopupRules ??= DefaultPopupRules();
                    cfg.JunkCheckedIds ??= new List<string>();
                    cfg.DuplicateRoots ??= new List<string>();
                    cfg.ExcludePaths ??= new List<string>();
                    ExcludeList.Bind(cfg);   // 排除名单跟着配置走，CLI 自检与界面都生效
                    return cfg;
                }
            }
        }
        catch (Exception ex) { Log.Warn("读取配置失败，使用默认配置：" + ex.Message); }
        var fresh = new AppConfig();
        ExcludeList.Bind(fresh);
        return fresh;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOpts));
        }
        catch (Exception ex) { Log.Error("保存配置失败", ex); }
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public AppConfig Clone() => JsonSerializer.Deserialize<AppConfig>(JsonSerializer.Serialize(this, JsonOpts), JsonOpts);
}
