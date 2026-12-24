using System.Text;

namespace PcCleaner.Core;

/// <summary>
/// 极简 Markdown → HTML 渲染器：只实现 README 里真正用到的语法
/// （标题、段落、无序/有序列表、表格、围栏代码块、引用、分隔线、粗体/斜体/行内代码/链接）。
/// 不引第三方库，保证单文件离线发布、任何机器都能渲染。
/// </summary>
public static class Markdown
{
    public sealed record TocEntry(int Level, string Text, string Id);

    public sealed class Result
    {
        public string Html { get; set; } = string.Empty;
        public List<TocEntry> Toc { get; } = new();
    }

    public static Result Render(string markdown)
    {
        var result = new Result();
        var sb = new StringBuilder(markdown.Length * 2);
        var lines = (markdown ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

        int i = 0;
        int sec = 0;
        bool inList = false, inOrderedList = false;

        void CloseLists()
        {
            if (inList) { sb.AppendLine("</ul>"); inList = false; }
            if (inOrderedList) { sb.AppendLine("</ol>"); inOrderedList = false; }
        }

        while (i < lines.Length)
        {
            var raw = lines[i];
            var line = raw.TrimEnd();
            var trimmed = line.Trim();

            // —— 围栏代码块 ——
            if (trimmed.StartsWith("```"))
            {
                CloseLists();
                var lang = trimmed.Substring(3).Trim();
                sb.Append("<pre class=\"code\"><code");
                if (lang.Length > 0) sb.Append(" class=\"lang-").Append(EscapeAttr(lang)).Append('"');
                sb.Append('>');
                i++;
                var code = new StringBuilder();
                while (i < lines.Length && !lines[i].TrimStart().StartsWith("```"))
                {
                    code.AppendLine(lines[i]);
                    i++;
                }
                if (i < lines.Length) i++; // 跳过结束围栏
                sb.Append(Escape(code.ToString())).AppendLine("</code></pre>");
                continue;
            }

            // —— 空行 ——
            if (trimmed.Length == 0)
            {
                CloseLists();
                i++;
                continue;
            }

            // —— 分隔线 ——
            if (trimmed.Length >= 3 && trimmed.All(c => c == '-' || c == '*' || c == '_') &&
                (trimmed.All(c => c == '-') || trimmed.All(c => c == '*') || trimmed.All(c => c == '_')))
            {
                CloseLists();
                sb.AppendLine("<hr/>");
                i++;
                continue;
            }

            // —— 标题 ——
            if (trimmed.StartsWith("#"))
            {
                int level = 0;
                while (level < trimmed.Length && trimmed[level] == '#') level++;
                if (level <= 6 && level < trimmed.Length && trimmed[level] == ' ')
                {
                    CloseLists();
                    var text = trimmed.Substring(level + 1).Trim().TrimEnd('#').Trim();
                    var id = "sec" + (++sec);
                    sb.Append($"<h{level} id=\"{id}\">").Append(Inline(text)).AppendLine($"</h{level}>");
                    result.Toc.Add(new TocEntry(level, StripInline(text), id));
                    i++;
                    continue;
                }
            }

            // —— 表格：当前行以 | 开头，且下一行是 |---| 分隔行 ——
            if (trimmed.StartsWith("|") && i + 1 < lines.Length && IsTableSeparator(lines[i + 1]))
            {
                CloseLists();
                var headers = SplitRow(trimmed);
                i += 2;
                sb.AppendLine("<table><thead><tr>");
                foreach (var h in headers)
                    sb.Append("<th>").Append(Inline(h)).Append("</th>");
                sb.AppendLine("</tr></thead><tbody>");

                while (i < lines.Length && lines[i].Trim().StartsWith("|"))
                {
                    var cells = SplitRow(lines[i].Trim());
                    sb.Append("<tr>");
                    for (int c = 0; c < headers.Count; c++)
                        sb.Append("<td>").Append(Inline(c < cells.Count ? cells[c] : "")).Append("</td>");
                    sb.AppendLine("</tr>");
                    i++;
                }
                sb.AppendLine("</tbody></table>");
                continue;
            }

            // —— 引用 ——
            if (trimmed.StartsWith(">"))
            {
                CloseLists();
                var text = trimmed.Substring(1).Trim();
                sb.Append("<blockquote>").Append(Inline(text)).AppendLine("</blockquote>");
                i++;
                continue;
            }

            // —— 列表 ——
            var listMatch = System.Text.RegularExpressions.Regex.Match(line, @"^(\s*)([-*+]|\d+[.)])\s+(.*)$");
            if (listMatch.Success)
            {
                bool ordered = char.IsDigit(listMatch.Groups[2].Value[0]);
                int indent = listMatch.Groups[1].Value.Replace("\t", "  ").Length;
                var text = listMatch.Groups[3].Value;

                if (ordered && !inOrderedList) { CloseLists(); sb.AppendLine("<ol>"); inOrderedList = true; }
                else if (!ordered && !inList) { CloseLists(); sb.AppendLine("<ul>"); inList = true; }
                else if (ordered != inOrderedList) { CloseLists(); sb.AppendLine(ordered ? "<ol>" : "<ul>"); if (ordered) inOrderedList = true; else inList = true; }

                var cls = indent >= 2 ? " class=\"sub\"" : "";
                sb.Append("<li").Append(cls).Append('>').Append(Inline(text)).AppendLine("</li>");
                i++;
                continue;
            }

            // —— 普通段落（连续非空行合并）——
            CloseLists();
            var para = new StringBuilder(Inline(trimmed));
            i++;
            while (i < lines.Length)
            {
                var t = lines[i].Trim();
                if (t.Length == 0) break;
                if (t.StartsWith("#") || t.StartsWith("```") || t.StartsWith("|") || t.StartsWith(">")) break;
                if (System.Text.RegularExpressions.Regex.IsMatch(lines[i], @"^\s*([-*+]|\d+[.)])\s+")) break;
                para.Append("<br/>").Append(Inline(t));
                i++;
            }
            sb.Append("<p>").Append(para).AppendLine("</p>");
        }

        CloseLists();
        result.Html = sb.ToString();
        return result;
    }

    private static bool IsTableSeparator(string line)
    {
        var t = line.Trim();
        if (!t.StartsWith("|") || !t.EndsWith("|") || t.Length < 3) return false;
        foreach (var ch in t)
            if (ch != '|' && ch != '-' && ch != ':' && ch != ' ') return false;
        return t.Contains('-');
    }

    private static List<string> SplitRow(string line)
    {
        var t = line.Trim();
        if (t.StartsWith("|")) t = t.Substring(1);
        if (t.EndsWith("|")) t = t.Substring(0, t.Length - 1);
        return t.Split('|').Select(c => c.Trim()).ToList();
    }

    /// <summary>行内元素：先转义 HTML，再处理 `代码`、**粗体**、*斜体*、[文字](链接)。</summary>
    private static string Inline(string text)
    {
        var s = Escape(text);

        // 行内代码（先做，避免代码里的星号被当成粗体）
        s = System.Text.RegularExpressions.Regex.Replace(s, "`([^`]+)`", m => "<code>" + m.Groups[1].Value + "</code>");

        // 粗体 / 斜体
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\*\*([^*]+)\*\*", "<strong>$1</strong>");
        s = System.Text.RegularExpressions.Regex.Replace(s, @"(?<!\*)\*([^*\n]+)\*(?!\*)", "<em>$1</em>");

        // 链接 [文字](地址)
        s = System.Text.RegularExpressions.Regex.Replace(s,
            @"\[([^\]]+)\]\(([^)\s]+)\)",
            m => $"<a href=\"{m.Groups[2].Value}\">{m.Groups[1].Value}</a>");

        return s;
    }

    private static string StripInline(string text)
    {
        var s = text;
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\*\*([^*]+)\*\*", "$1");
        s = System.Text.RegularExpressions.Regex.Replace(s, @"[`*]", "");
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\[([^\]]+)\]\([^)]*\)", "$1");
        return s.Trim();
    }

    public static string Escape(string s)
    {
        var sb = new StringBuilder(s.Length + 16);
        foreach (var c in s)
        {
            switch (c)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '"': sb.Append("&quot;"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    private static string EscapeAttr(string s) => Escape(s).Replace("'", "&#39;");
}
