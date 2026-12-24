using System.Text;

namespace PcCleaner.Core;

/// <summary>统一日志组件：所有扫描、清理、迁移动作都落到 cleaner_log.txt。</summary>
public static class Log
{
    private static readonly object Gate = new();

    public static string Dir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PcCleaner");

    public static string FilePath { get; } = Path.Combine(Dir, "cleaner_log.txt");

    /// <summary>每写一行日志触发一次，界面可订阅后追加到“操作日志”面板。</summary>
    public static event Action<string> LineWritten;

    static Log()
    {
        try { Directory.CreateDirectory(Dir); } catch { /* 忽略 */ }
    }

    public static void Info(string msg) => Write("INFO ", msg);
    public static void Warn(string msg) => Write("WARN ", msg);
    public static void Error(string msg) => Write("ERROR", msg);

    public static void Error(string msg, Exception ex)
    {
        if (ex == null) { Error(msg); return; }
        Error($"{msg} :: {ex.GetType().Name}: {ex.Message}");
    }

    private static void Write(string level, string msg)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{level}] {msg}";
        lock (Gate)
        {
            try
            {
                RotateIfNeeded();
                File.AppendAllText(FilePath, line + Environment.NewLine, Encoding.UTF8);
            }
            catch { /* 日志写失败不能影响主流程 */ }
        }

        try { LineWritten?.Invoke(line); } catch { }
    }

    private static void RotateIfNeeded()
    {
        try
        {
            var fi = new FileInfo(FilePath);
            if (fi.Exists && fi.Length > 5 * 1024 * 1024)
            {
                var old = Path.Combine(Dir, "cleaner_log.old.txt");
                if (File.Exists(old)) File.Delete(old);
                File.Move(FilePath, old);
            }
        }
        catch { }
    }
}
