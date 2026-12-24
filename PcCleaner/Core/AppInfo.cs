using System.Reflection;

namespace PcCleaner.Core;

/// <summary>版本与自身路径这类"关于信息"的唯一来源，界面里不要再手写版本号。</summary>
public static class AppInfo
{
    public const string Name = "电脑清理与 C 盘瘦身";

    /// <summary>形如 1.5.0（取自程序集版本，改 csproj 的 Version 即可全界面同步）。</summary>
    public static string Version
    {
        get
        {
            try
            {
                var v = Assembly.GetExecutingAssembly().GetName().Version;
                if (v == null) return "0.0.0";
                // 主.次.修订 三段都显示（1.5.0 的 Build 为 0，以前会被省成 1.5，和发布号对不上）
                if (v.Revision > 0) return $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}";
                return $"{v.Major}.{v.Minor}.{v.Build}";
            }
            catch { return "0.0.0"; }
        }
    }

    public static string VersionTag => "v" + Version;

    /// <summary>exe 所在目录（单文件发布时就是解压/安装目录）。</summary>
    public static string ExeDir
    {
        get
        {
            try { return Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory; }
            catch { return AppContext.BaseDirectory; }
        }
    }

    /// <summary>运行目录里是否有外部 README.md（发布包会带一份，方便直接打开）。</summary>
    public static string ExternalReadme
    {
        get
        {
            try
            {
                var p = Path.Combine(ExeDir, "README.md");
                return File.Exists(p) ? p : null;
            }
            catch { return null; }
        }
    }
}
