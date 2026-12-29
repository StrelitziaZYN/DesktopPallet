using System.Text;

namespace DesktopPallet.ProviderSdk;

/// <summary>
/// 通用块结构（框架中立）：标准 Markdown 解析的中间产物，只描述块类型、层级、文本与行内样式，
/// 不依赖任何 WidgetFrame* 宿主契约。由 provider 映射为框架中立的通用只读显示原语。
/// </summary>
public sealed class MarkdownBlock
{
    /// <summary>通用块类型：paragraph / heading / list / quote / code / rule / task。</summary>
    public string Kind { get; set; } = "paragraph";
    /// <summary>块级层级（0 基）：标题级别、列表嵌套、引用深度。</summary>
    public int Level { get; set; }
    /// <summary>去除块标记与行内标记后的显示文本。</summary>
    public string Text { get; set; } = "";
    /// <summary>行内通用样式段，Start/Length 为 Text 的 UTF-16 下标。</summary>
    public List<MarkdownSpan> Spans { get; set; } = new();
    /// <summary>建议行高（字号倍数），供 provider 映射为 ListRowHeight。</summary>
    public double RowHeight { get; set; } = 1.45;
    /// <summary>建议元素字号比例，供 provider 映射为 FontScale。</summary>
    public double FontScale { get; set; } = 1;
}

/// <summary>通用行内样式段（与宿主 WidgetTextStyle 一一对应，但不引用宿主契约）。</summary>
public sealed class MarkdownSpan
{
    public int Start { get; set; }
    public int Length { get; set; }
    public double FontScale { get; set; } = 1;
    public bool Bold { get; set; }
    public bool Italic { get; set; }
    public bool Code { get; set; }
    public bool Strike { get; set; }
}

/// <summary>
/// 标准 Markdown 解析（只读渲染用）：把 Markdown 原文解析为通用块序列。
/// 覆盖 ATX 标题、有序/无序列表、任务列表、引用、围栏代码块、分隔线、段落，
/// 以及 **粗体** / *斜体* / `行内代码` / ~~删除线~~ / [链接](url) 行内语法。
///
/// 该组件属于 ProviderSdk 共享层，由各 provider 引用；Core/Host 只认识通用显示原语，
/// 不认识 Markdown 语义，因此标准解析不会破坏框架中立。
/// </summary>
public static class MarkdownParser
{
    private const int MaxBlocks = 200;

    public static List<MarkdownBlock> Parse(string? markdown)
    {
        var blocks = new List<MarkdownBlock>();
        if (string.IsNullOrEmpty(markdown)) return blocks;
        string[] lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        bool inFence = false;
        for (int li = 0; li < lines.Length && blocks.Count < MaxBlocks; li++)
        {
            string raw = lines[li];
            string trimmed = raw.TrimEnd();
            // 围栏代码块
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue;
            }
            if (inFence)
            {
                var (ct, cs) = ParseInline(trimmed);
                blocks.Add(new MarkdownBlock { Kind = "code", Text = ct, Spans = cs, RowHeight = 1.3, FontScale = 0.92 });
                continue;
            }
            // 空行 -> 紧凑间隔
            if (trimmed.Length == 0)
            {
                blocks.Add(new MarkdownBlock { Kind = "paragraph", Text = "", RowHeight = 0.5 });
                continue;
            }
            // 分隔线
            if (IsRule(trimmed))
            {
                blocks.Add(new MarkdownBlock { Kind = "rule", Text = "", RowHeight = 0.7 });
                continue;
            }
            string work = raw;
            int indent = 0;
            while (indent < work.Length && (work[indent] == ' ' || work[indent] == '\t')) indent++;
            int level = Math.Clamp(indent / 2, 0, 5);
            string body = work[indent..];
            string kind = "paragraph";
            double rowH = 1.45, fontScale = 1;
            // 引用（可嵌套）
            int quoteDepth = 0;
            while (body.StartsWith(">", StringComparison.Ordinal))
            {
                quoteDepth++;
                body = body[1..];
                if (body.StartsWith(" ", StringComparison.Ordinal)) body = body[1..];
            }
            if (quoteDepth > 0) { kind = "quote"; level = Math.Clamp(level + quoteDepth - 1, 0, 5); }
            // ATX 标题
            int hashes = 0;
            while (hashes < body.Length && hashes < 6 && body[hashes] == '#') hashes++;
            if (hashes > 0 && hashes < body.Length && body[hashes] == ' ')
            {
                kind = "heading";
                level = hashes - 1;
                body = body[(hashes + 1)..];
                fontScale = Math.Clamp(1.42 - level * 0.1, 1.02, 1.42);
                rowH = 1.9 - level * 0.12;
            }
            else
            {
                // 任务列表
                string? task = TaskPrefix(body);
                if (task != null)
                {
                    kind = "task"; body = task; rowH = 1.45;
                }
                else
                {
                    // 无序列表
                    if (body.Length >= 2 && (body[0] == '-' || body[0] == '*' || body[0] == '+') && body[1] == ' ')
                    { kind = "list"; body = "•  " + body[2..]; rowH = 1.45; }
                    else
                    {
                        // 有序列表 1. / 2. 等
                        int dot = body.IndexOf('.');
                        if (dot > 0 && dot <= 3 && body[..dot].All(char.IsDigit)
                            && dot + 1 < body.Length && body[dot + 1] == ' ')
                        { kind = "list"; body = body[..(dot + 1)] + "  " + body[(dot + 2)..]; rowH = 1.45; }
                    }
                }
            }
            var (text, spans) = ParseInline(body);
            if (kind == "heading" && text.Length > 0)
                spans.Insert(0, new MarkdownSpan { Start = 0, Length = text.Length, Bold = true });
            blocks.Add(new MarkdownBlock
            {
                Kind = kind, Level = level, Text = text, Spans = spans,
                RowHeight = rowH, FontScale = fontScale,
            });
        }
        return blocks;
    }

    private static bool IsRule(string t)
    {
        if (t.Length < 3) return false;
        char c = t[0];
        if (c != '-' && c != '*' && c != '_') return false;
        int count = 0;
        foreach (char ch in t)
        {
            if (ch != c && ch != ' ') return false;
            if (ch == c) count++;
        }
        return count >= 3;
    }

    private static string? TaskPrefix(string body)
    {
        if (body.Length < 5 || body[0] != '-' || body[1] != ' ') return null;
        string p = body[2..];
        if (p.StartsWith("[ ] ", StringComparison.Ordinal)) return "☐  " + p[4..];
        if (p.StartsWith("[x] ", StringComparison.OrdinalIgnoreCase)) return "☑  " + p[4..];
        return null;
    }

    private static (string Text, List<MarkdownSpan> Spans) ParseInline(string raw)
    {
        var sb = new StringBuilder();
        var spans = new List<MarkdownSpan>();
        int i = 0;
        while (i < raw.Length)
        {
            // 行内代码 `...`
            if (raw[i] == '`')
            {
                int close = raw.IndexOf('`', i + 1);
                if (close > i + 1)
                {
                    int start = sb.Length;
                    string inner = raw[(i + 1)..close];
                    sb.Append(inner);
                    spans.Add(new MarkdownSpan { Start = start, Length = inner.Length, Code = true });
                    i = close + 1;
                    continue;
                }
            }
            // **粗体**
            if (i + 1 < raw.Length && raw[i] == '*' && raw[i + 1] == '*')
            {
                int close = raw.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (close > i + 2)
                {
                    int start = sb.Length;
                    string inner = raw[(i + 2)..close];
                    sb.Append(inner);
                    spans.Add(new MarkdownSpan { Start = start, Length = inner.Length, Bold = true });
                    i = close + 2;
                    continue;
                }
            }
            // ~~删除线~~
            if (i + 1 < raw.Length && raw[i] == '~' && raw[i + 1] == '~')
            {
                int close = raw.IndexOf("~~", i + 2, StringComparison.Ordinal);
                if (close > i + 2)
                {
                    int start = sb.Length;
                    string inner = raw[(i + 2)..close];
                    sb.Append(inner);
                    spans.Add(new MarkdownSpan { Start = start, Length = inner.Length, Strike = true });
                    i = close + 2;
                    continue;
                }
            }
            // 链接 [text](url)：仅显示 text
            if (raw[i] == '[')
            {
                int mid = raw.IndexOf("](", i + 1, StringComparison.Ordinal);
                int end = mid > 0 ? raw.IndexOf(')', mid + 2) : -1;
                if (end > mid)
                {
                    int start = sb.Length;
                    string label = raw[(i + 1)..mid];
                    sb.Append(label);
                    spans.Add(new MarkdownSpan { Start = start, Length = label.Length, Italic = true });
                    i = end + 1;
                    continue;
                }
            }
            // *斜体* / _斜体_
            if (raw[i] == '*' || raw[i] == '_')
            {
                char mark = raw[i];
                int close = raw.IndexOf(mark, i + 1);
                if (close > i + 1)
                {
                    int start = sb.Length;
                    string inner = raw[(i + 1)..close];
                    sb.Append(inner);
                    spans.Add(new MarkdownSpan { Start = start, Length = inner.Length, Italic = true });
                    i = close + 1;
                    continue;
                }
            }
            sb.Append(raw[i]);
            i++;
        }
        return (sb.ToString(), spans);
    }
}
