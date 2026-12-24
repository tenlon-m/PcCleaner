using System.Drawing;
using System.Windows.Forms;

namespace PcCleaner.UI;

/// <summary>程序图标：优先用嵌入的 app.ico（多尺寸），取不到时退到 exe 关联图标。</summary>
public static class AppIcon
{
    private static Icon _cached;

    public static Icon Get()
    {
        if (_cached != null) return _cached;

        try
        {
            using var s = typeof(AppIcon).Assembly.GetManifestResourceStream("PcCleaner.app.ico");
            if (s != null)
            {
                _cached = new Icon(s);
                return _cached;
            }
        }
        catch { }

        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                var ico = Icon.ExtractAssociatedIcon(exe);
                if (ico != null) { _cached = ico; return _cached; }
            }
        }
        catch { }

        _cached = SystemIcons.Shield;
        return _cached;
    }

    /// <summary>托盘用小尺寸图标（16×16 或系统 DPI 对应尺寸）。</summary>
    public static Icon Small()
    {
        try { return new Icon(Get(), SystemInformation.SmallIconSize); }
        catch { return Get(); }
    }
}
