using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using PcCleaner.Core;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace PcCleaner.Translate;

/// <summary>
/// 屏幕 OCR 取词：给“不开放无障碍接口”的软件（游戏、自绘界面、部分 Electron/国产客户端）兜底。
/// 用 Windows 自带的离线 OCR（Windows.Media.Ocr），不联网、不用额外装引擎。
/// 做法：把指针周围一小块屏幕放大 2 倍后识别，挑离指针最近的那一行、再挑最近的那个词。
/// </summary>
public static class ScreenOcr
{
    private static OcrEngine _engine;
    private static bool _tried;
    private static readonly object Lock = new();

    /// <summary>本机是否装了可用的 OCR 语言包。</summary>
    public static bool Available
    {
        get { EnsureEngine(); return _engine != null; }
    }

    public static string EngineName
        => Available ? "屏幕 OCR（" + _engine.RecognizerLanguage.LanguageTag + "）" : "屏幕 OCR 不可用";

    private static void EnsureEngine()
    {
        if (_tried) return;
        lock (Lock)
        {
            if (_tried) return;
            _tried = true;
            try
            {
                _engine = OcrEngine.TryCreateFromUserProfileLanguages();
                if (_engine == null)
                {
                    foreach (var tag in new[] { "zh-Hans-CN", "zh-Hans", "en-US", "en-GB" })
                    {
                        _engine = OcrEngine.TryCreateFromLanguage(new Language(tag));
                        if (_engine != null) break;
                    }
                }
                Log.Info("[OCR] 引擎：" + (_engine?.RecognizerLanguage.LanguageTag ?? "无可用语言包"));
            }
            catch (Exception ex) { Log.Warn("[OCR] 初始化失败：" + ex.Message); }
        }
    }

    /// <summary>读出指针周围的文字（失败返回 null）。必须在后台线程调用，内部会截图 + 识别。</summary>
    public static async Task<GrabResult> GrabAtPointAsync(int screenX, int screenY)
    {
        EnsureEngine();
        if (_engine == null)
            return new GrabResult { Text = null, Strategy = "屏幕 OCR 不可用（系统没装 OCR 语言包：设置 → 时间和语言 → 语言 → 中文/英文 的可选功能里加「光学字符识别」）" };

        try
        {
            // 取指针周围一块区域，宽一点以便容纳整行
            int boxW = 560, boxH = 180;
            var screen = System.Windows.Forms.SystemInformation.VirtualScreen;
            int left = Math.Clamp(screenX - boxW / 2, screen.Left, Math.Max(screen.Left, screen.Right - boxW));
            int top = Math.Clamp(screenY - boxH / 2, screen.Top, Math.Max(screen.Top, screen.Bottom - boxH));
            int w = Math.Min(boxW, screen.Width);
            int h = Math.Min(boxH, screen.Height);

            using var raw = new Bitmap(w, h);
            using (var g = Graphics.FromImage(raw)) g.CopyFromScreen(left, top, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);

            // 放大 2 倍再识别，小字号命中率高很多
            const int scale = 2;
            using var big = new Bitmap(w * scale, h * scale);
            using (var g = Graphics.FromImage(big))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(raw, 0, 0, big.Width, big.Height);
            }

            SoftwareBitmap sb;
            using (var ms = new MemoryStream())
            {
                big.Save(ms, ImageFormat.Bmp);
                ms.Position = 0;
                using var ras = ms.AsRandomAccessStream();
                var decoder = await BitmapDecoder.CreateAsync(ras).AsTask().ConfigureAwait(false);
                sb = await decoder.GetSoftwareBitmapAsync().AsTask().ConfigureAwait(false);
            }

            var result = await _engine.RecognizeAsync(sb).AsTask().ConfigureAwait(false);
            if (result == null || result.Lines.Count == 0)
                return new GrabResult { Text = null, Strategy = "屏幕 OCR 没认出文字" };

            // 指针在放大图里的坐标
            double px = (screenX - left) * (double)scale;
            double py = (screenY - top) * (double)scale;

            OcrLine bestLine = null;
            double bestLineDist = double.MaxValue;
            foreach (var line in result.Lines)
            {
                var r = Bounds(line.Words, scale);
                double dist = DistanceToRect(px, py, r, scale);
                if (dist < bestLineDist) { bestLineDist = dist; bestLine = line; }
            }
            if (bestLine == null) return new GrabResult { Text = null, Strategy = "屏幕 OCR 没认出文字" };

            // 行内挑最近的词
            var words = bestLine.Words.Where(x => !string.IsNullOrWhiteSpace(x.Text)).ToList();
            if (words.Count == 0)
                return new GrabResult { Text = null, Strategy = "屏幕 OCR 没认出文字" };

            int bestIdx = 0;
            double bestWordDist = double.MaxValue;
            for (int i = 0; i < words.Count; i++)
            {
                double dist = DistanceToRect(px, py, words[i].BoundingRect, scale);
                if (dist < bestWordDist) { bestWordDist = dist; bestIdx = i; }
            }

            string word = words[bestIdx].Text;

            // 中文常被切成单字：把相邻的单字拼成 2–4 个字的词
            if (IsSingleCjk(word))
            {
                int from = bestIdx, to = bestIdx;
                while (from > 0 && to - from + 1 < 4 && IsSingleCjk(words[from - 1].Text) && Adjacent(words[from - 1].BoundingRect, words[from].BoundingRect, scale)) from--;
                while (to < words.Count - 1 && to - from + 1 < 4 && IsSingleCjk(words[to + 1].Text) && Adjacent(words[to].BoundingRect, words[to + 1].BoundingRect, scale)) to++;
                if (to > from) word = string.Concat(words.Skip(from).Take(to - from + 1).Select(x => x.Text));
            }

            var cleaned = WordGrabber.Clean(word);
            if (cleaned == null) return new GrabResult { Text = null, Strategy = "屏幕 OCR 认出的内容不像词" };
            return new GrabResult { Text = cleaned, Strategy = "屏幕 OCR" };
        }
        catch (Exception ex)
        {
            Log.Warn("[OCR] 取词失败：" + ex.Message);
            return new GrabResult { Text = null, Strategy = "屏幕 OCR 出错：" + ex.Message };
        }
    }

    private static bool IsSingleCjk(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        s = s.Trim();
        return s.Length == 1 && s[0] >= 0x4E00 && s[0] <= 0x9FFF;
    }

    /// <summary>两个词的框是否紧挨着（同一行、间距小于半个字高）。</summary>
    private static bool Adjacent(Windows.Foundation.Rect a, Windows.Foundation.Rect b, int scale)
    {
        double gap = b.X - (a.X + a.Width);
        double height = Math.Max(a.Height, b.Height);
        return gap >= -1 && gap <= height * 0.6;
    }

    /// <summary>把一行里所有词的框合成一个包围框。</summary>
    private static Windows.Foundation.Rect Bounds(IReadOnlyList<OcrWord> words, int scale)
    {
        double l = double.MaxValue, t = double.MaxValue, r = double.MinValue, b = double.MinValue;
        foreach (var w in words)
        {
            l = Math.Min(l, w.BoundingRect.X);
            t = Math.Min(t, w.BoundingRect.Y);
            r = Math.Max(r, w.BoundingRect.X + w.BoundingRect.Width);
            b = Math.Max(b, w.BoundingRect.Y + w.BoundingRect.Height);
        }
        if (l > r) return new Windows.Foundation.Rect(0, 0, 0, 0);
        return new Windows.Foundation.Rect(l, t, r - l, b - t);
    }

    /// <summary>点到矩形的距离（在矩形内为 0），并乘以 0.25 让“行内”优先于“离得远的一行”。</summary>
    private static double DistanceToRect(double x, double y, Windows.Foundation.Rect rect, int scale)
    {
        double dx = Math.Max(0, Math.Max(rect.X - x, x - (rect.X + rect.Width)));
        double dy = Math.Max(0, Math.Max(rect.Y - y, y - (rect.Y + rect.Height)));
        return Math.Sqrt(dx * dx + dy * dy);
    }
}
