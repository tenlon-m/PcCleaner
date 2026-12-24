using System.Windows.Automation;
using System.Windows.Automation.Text;
using PcCleaner.Core;

namespace PcCleaner.Translate;

/// <summary>取词结果：成功时 Text 非空，并记录命中的技术手段，便于排查。</summary>
public sealed class GrabResult
{
    public string Text { get; init; }
    public string Strategy { get; init; }
    public bool Ok => !string.IsNullOrEmpty(Text);
}

/// <summary>
/// 取词：按 UIA 文本模式 → UIA 元素名称 → MSAA（LegacyIAccessible）多级回退读取鼠标下的文字。
/// 浏览器里指针命中的往往是叶子节点，TextPattern 只挂在祖先的 Document 上，因此必须向上找。
/// </summary>
public static class WordGrabber
{
    public static GrabResult GrabAtPoint(int x, int y)
    {
        var point = new System.Windows.Point(x, y);
        AutomationElement element = null;

        try { element = AutomationElement.FromPoint(point); }
        catch (ElementNotAvailableException) { return Fail("指针下的窗口已关闭"); }
        catch (Exception ex)
        {
            Log.Warn("[取词] FromPoint 失败：" + ex.Message);
            return Fail("无法读取指针下的窗口（" + ex.Message + "）");
        }

        if (element == null) return Fail("指针下没有可读取的界面元素");

        // 1) UIA 文本模式：元素本身与最多 7 层祖先（浏览器/记事本/Word 的文本容器通常在祖先上）
        var node = element;
        for (int level = 1; level <= 7 && node != null; level++)
        {
            var text = TryTextPattern(node, point);
            if (text != null)
                return new GrabResult { Text = text, Strategy = level == 1 ? "UIA 文本模式" : $"UIA 文本模式（向上第 {level} 层）" };

            try { node = TreeWalker.ControlViewWalker.GetParent(node); }
            catch { node = null; }
        }

        // 2) 元素名称：链接、按钮、列表项的文字通常放在 Name 上
        var name = Clean(SafeName(element));
        if (name != null) return new GrabResult { Text = name, Strategy = "UIA 元素名称" };

        // 3) 值模式：输入框、地址栏等把文字放在 Value 上
        var value = TryValue(element);
        if (value != null) return new GrabResult { Text = value, Strategy = "UIA 值模式" };

        var valueParent = TryValueAncestors(element);
        if (valueParent != null) return new GrabResult { Text = valueParent, Strategy = "UIA 值模式（祖先节点）" };

        return Fail("该窗口没有开放文字接口（常见于游戏、自绘界面、部分 PDF 阅读器）");
    }

    /// <summary>旧接口，保留给其他调用方。</summary>
    public static string GetWordUnderPoint(int x, int y) => GrabAtPoint(x, y).Text;

    private static GrabResult Fail(string reason) => new GrabResult { Text = null, Strategy = reason };

    private static string TryTextPattern(AutomationElement element, System.Windows.Point point)
    {
        try
        {
            if (!element.TryGetCurrentPattern(TextPattern.Pattern, out var patternObj) || patternObj is not TextPattern pattern)
                return null;

            TextPatternRange range;
            try { range = pattern.RangeFromPoint(point); } catch { return null; }
            if (range == null) return null;

            try { range.ExpandToEnclosingUnit(TextUnit.Word); } catch { }

            string raw;
            try { raw = range.GetText(400); } catch { return null; }
            return Clean(raw);
        }
        catch (ElementNotAvailableException) { return null; }
        catch (Exception ex)
        {
            Log.Warn("[取词] 文本模式失败：" + ex.Message);
            return null;
        }
    }

    private static string TryValue(AutomationElement element)
    {
        try
        {
            if (!element.TryGetCurrentPattern(ValuePattern.Pattern, out var obj) || obj is not ValuePattern p)
                return null;
            var text = Clean(p.Current.Value);
            if (text == null) return null;
            // 值模式下没有词边界，只取指针所在的行或整段时可能过长，这里限制长度
            return text.Length > 200 ? text.Substring(0, 200) : text;
        }
        catch { return null; }
    }

    private static string TryValueAncestors(AutomationElement element)
    {
        var node = element;
        for (int i = 0; i < 4 && node != null; i++)
        {
            try { node = TreeWalker.ControlViewWalker.GetParent(node); }
            catch { return null; }
            if (node == null) return null;
            var t = TryValue(node);
            if (t != null && t.Length <= 60) return t;
        }
        return null;
    }

    private static string SafeName(AutomationElement element)
    {
        try
        {
            var n = element.Current.Name;
            if (string.IsNullOrWhiteSpace(n)) return null;
            // 窗口类的 Name 就是标题栏文字（例如“电脑清理与 C 盘瘦身”），指着空白处不该把它当词取
            var type = element.Current.ControlType;
            if (type == ControlType.Window || type == ControlType.Pane && n.Contains(" - ", StringComparison.Ordinal)) return null;
            // 文本类控件（Label、静态文本）的 Name 就是正文，长句也应翻译；
            // 其它控件（按钮、标签页、窗口标题）太长时多半是标题，直接不用
            int limit = type == ControlType.Text ? 400 : 60;
            return n.Length > limit ? null : n;
        }
        catch { return null; }
    }

    /// <summary>清理取到的文字：去掉换行、多余空白与首尾标点，过滤明显不是词的内容。</summary>
    public static string Clean(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        var cleaned = text.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ").Trim();
        cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, @"\s{2,}", " ");
        while (cleaned.Length > 0 && IsEdgePunctuation(cleaned[0])) cleaned = cleaned.Substring(1);
        while (cleaned.Length > 0 && IsEdgePunctuation(cleaned[^1])) cleaned = cleaned[..^1];
        cleaned = cleaned.Trim();

        if (cleaned.Length == 0) return null;
        if (cleaned.Length > 200) cleaned = cleaned.Substring(0, 200);

        bool hasWordChar = false;
        foreach (var ch in cleaned)
        {
            if (char.IsLetter(ch) || (ch >= 0x4E00 && ch <= 0x9FFF)) { hasWordChar = true; break; }
        }
        return hasWordChar ? cleaned : null;
    }

    private static bool IsEdgePunctuation(char c)
    {
        const string puncts = " \t\r\n,.;:!?\"'()[]{}<>，。；：！？、“”‘’（）《》【】…·-—|/\\*#@~`+=%^&$";
        return puncts.IndexOf(c) >= 0;
    }
}
