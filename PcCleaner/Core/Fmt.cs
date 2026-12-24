namespace PcCleaner.Core;

/// <summary>大小 / 速度格式化。</summary>
public static class Fmt
{
    private static readonly string[] Units = { "B", "KB", "MB", "GB", "TB", "PB" };

    public static string Size(long bytes)
    {
        if (bytes <= 0) return "0 B";
        double v = bytes;
        int i = 0;
        while (v >= 1024 && i < Units.Length - 1)
        {
            v /= 1024;
            i++;
        }
        return i == 0 ? $"{v:0} {Units[i]}" : $"{v:0.##} {Units[i]}";
    }

    public static string Speed(double bytesPerSecond) => Size((long)Math.Max(0, bytesPerSecond)) + "/s";

    public static string Time(TimeSpan ts)
    {
        if (ts.TotalHours >= 1) return $"{(int)ts.TotalHours} 小时 {ts.Minutes} 分";
        if (ts.TotalMinutes >= 1) return $"{ts.Minutes} 分 {ts.Seconds} 秒";
        return $"{ts.Seconds} 秒";
    }

    public static string Count(long n) => n >= 10000 ? $"{n:N0}" : n.ToString();
}
