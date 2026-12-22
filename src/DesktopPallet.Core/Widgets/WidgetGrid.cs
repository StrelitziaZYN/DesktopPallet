namespace DesktopPallet.Core.Widgets;

/// <summary>单个元素在功能区标准单元格网格中占用的列数/行数（默认 1×1）。</summary>
public readonly record struct WidgetGridSpan(int Cols, int Rows)
{
    public static WidgetGridSpan Default => new(1, 1);

    /// <summary>夹到合法范围：列数不超过容器列数，行数不超过 16。</summary>
    public WidgetGridSpan Normalize(int columns) => new(
        Math.Clamp(Cols <= 0 ? 1 : Cols, 1, Math.Max(1, columns)),
        Math.Clamp(Rows <= 0 ? 1 : Rows, 1, WidgetLimits.MaxRows));
}

/// <summary>元素在功能区标准单元格网格中的落位：列/行起点（以单元格为单位）与跨格数。</summary>
public readonly record struct WidgetGridPlacement(int Index, int Col, int Row, int SpanCols, int SpanRows)
{
    public int EndCol => Col + SpanCols;
    public int EndRow => Row + SpanRows;
}

/// <summary>内容框在单元格内的适配结果（物理像素）；保证图标 + 文本 + 追加行不超出所占单元格区域。</summary>
public readonly record struct WidgetCellContentFit(
    float IconSize,
    float GapY,
    float LabelHeight,
    float ContentHeight,
    float BoxWidth);

/// <summary>
/// 功能区标准单元格网格（纯计算，无渲染依赖）。
///
/// 规范：
/// 1. 托盘显示区预先划分为 columns × rows 个标准单元格；单元格尺寸严格等于桌面网格单元
///    （DesktopMetrics.CellWidth × CellHeight），显示区原点 (ExtX, ExtY) 与桌面图标网格原点对齐，
///    桌面网格尺寸变化时由宿主按新度量重算；
/// 2. 插件只声明每个元素占用的格子数量（spanCols × spanRows）与元素在所占单元格内的位置（cellAnchor，
///    九宫格锚点），不接触像素坐标；
/// 3. 宿主把元素按顺序放入“首个可容纳的连续空格”，并把元素内容限制在其所占单元格矩形内
///    （锚点定位 + 尺寸适配 + 单元格裁剪），从根上消除图标溢出、跨格探出与裁切。
/// </summary>
public sealed class WidgetGridLayout
{
    public int Columns { get; }
    public int TotalRows { get; }
    public IReadOnlyList<WidgetGridPlacement> Placements { get; }

    private WidgetGridLayout(int columns, int totalRows, List<WidgetGridPlacement> placements)
    {
        Columns = columns;
        TotalRows = totalRows;
        Placements = placements;
    }

    public static WidgetGridLayout Empty { get; } = new(1, 0, new List<WidgetGridPlacement>());

    /// <summary>
    /// 按顺序为每个元素在 columns 列的标准网格中寻找首个可容纳 spanCols×spanRows 的空位（行优先）。
    /// 1×1 元素与行优先顺序铺格完全一致；跨格元素按二维占位表避让，不会重叠。
    /// </summary>
    public static WidgetGridLayout Pack(int columns, IReadOnlyList<WidgetGridSpan>? spans)
    {
        int cols = Math.Max(1, columns);
        int n = spans?.Count ?? 0;
        var placements = new List<WidgetGridPlacement>(n);
        var occupied = new HashSet<long>();
        int totalRows = 0;

        static long Key(int row, int col) => ((long)row << 32) | (uint)col;

        for (int i = 0; i < n; i++)
        {
            var sp = (spans![i]).Normalize(cols);
            int sc = sp.Cols, sr = sp.Rows;
            int row = 0, col = 0;
            while (true)
            {
                bool fits = col + sc <= cols;
                if (fits)
                {
                    for (int dr = 0; dr < sr && fits; dr++)
                    {
                        for (int dc = 0; dc < sc; dc++)
                        {
                            if (occupied.Contains(Key(row + dr, col + dc))) { fits = false; break; }
                        }
                    }
                }
                if (fits) break;
                col++;
                if (col + sc > cols)
                {
                    col = 0;
                    row++;
                }
            }
            placements.Add(new WidgetGridPlacement(i, col, row, sc, sr));
            for (int dr = 0; dr < sr; dr++)
                for (int dc = 0; dc < sc; dc++)
                    occupied.Add(Key(row + dr, col + dc));
            if (row + sr > totalRows) totalRows = row + sr;
        }
        return new WidgetGridLayout(cols, totalRows, placements);
    }

    /// <summary>取某元素在场景中的单元格矩形（相对窗口原点，物理像素；已含滚动偏移）。</summary>
    public static (float X, float Y, float W, float H) RectOf(
        WidgetGridPlacement p, float cellW, float cellH, float extX, float extY, float scrollOffset)
    {
        return (extX + p.Col * cellW, extY + p.Row * cellH - scrollOffset,
            p.SpanCols * cellW, p.SpanRows * cellH);
    }

    /// <summary>候选九宫格锚点（cellAnchor）：元素内容框在其所占单元格区域内的位置。</summary>
    public static readonly string[] AllowedAnchors =
    {
        "topLeft", "topCenter", "topRight",
        "centerLeft", "center", "centerRight",
        "bottomLeft", "bottomCenter", "bottomRight",
    };

    /// <summary>默认锚点：水平居中、贴近单元格顶部（对应“图标在上、名称在下”的桌面条目布局）。</summary>
    public const string DefaultAnchor = "topCenter";

    public static bool IsAllowedAnchor(string? anchor)
    {
        if (string.IsNullOrWhiteSpace(anchor)) return false;
        for (int i = 0; i < AllowedAnchors.Length; i++)
            if (string.Equals(AllowedAnchors[i], anchor.Trim(), StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>解析锚点为 (水平 0左/1中/2右, 垂直 0上/1中/2下)；未识别或空串回退默认 topCenter。</summary>
    public static (int H, int V) ParseAnchor(string? anchor)
    {
        switch ((anchor ?? "").Trim().ToLowerInvariant())
        {
            case "topleft": return (0, 0);
            case "topcenter":
            case "top": return (1, 0);
            case "topright": return (2, 0);
            case "centerleft":
            case "left": return (0, 1);
            case "center":
            case "middle":
            case "centre": return (1, 1);
            case "centerright":
            case "right": return (2, 1);
            case "bottomleft": return (0, 2);
            case "bottomcenter":
            case "bottom": return (1, 2);
            case "bottomright": return (2, 2);
            default: return (1, 0);
        }
    }

    /// <summary>
    /// 把内容框（宽 contentW、高 contentH）按锚点放入单元格矩形 (rectX, rectY, rectW, rectH)，
    /// 四周保留 pad 内边距；内容尺寸超过可用区域时先夹小到可用区域，最终坐标夹在矩形内部，保证不越界。
    /// </summary>
    public static (float X, float Y) PlaceContent(
        float rectX, float rectY, float rectW, float rectH,
        float contentW, float contentH, string? anchor, float padX, float padY = 0f)
    {
        var (h, v) = ParseAnchor(anchor);
        float availW = Math.Max(0f, rectW - padX * 2f);
        float availH = Math.Max(0f, rectH - padY * 2f);
        float cw = Math.Clamp(contentW, 0f, availW);
        float ch = Math.Clamp(contentH, 0f, availH);
        float x = h switch
        {
            0 => rectX + padX,
            2 => rectX + rectW - padX - cw,
            _ => rectX + (rectW - cw) / 2f,
        };
        float y = v switch
        {
            0 => rectY + padY,
            2 => rectY + rectH - padY - ch,
            _ => rectY + (rectH - ch) / 2f,
        };
        x = Math.Clamp(x, rectX, Math.Max(rectX, rectX + rectW - cw));
        y = Math.Clamp(y, rectY, Math.Max(rectY, rectY + rectH - ch));
        return (x, y);
    }

    /// <summary>
    /// 计算标准单元格内“图标 - 名称 - 可选副文本/进度条”的适配尺寸：
    /// 优先使用桌面图标尺寸 preferredIcon；单元格过矮/过窄时同比缩小图标，保证图标与标签完整落在单元格内。
    /// </summary>
    public static WidgetCellContentFit FitCellContent(
        float itemW, float itemH, float preferredIcon, float scale,
        float measuredTextHeight, bool hasSubText, bool hasValue, float padX = 0f)
    {
        float s = Math.Max(0.5f, scale);
        float gapY = 5.0f * s;
        float barH = 4.0f * s;
        float subH = 10.5f * s * 1.35f;
        float lineH = 12.0f * s * 1.34f;
        // 含副文本/进度条时名称行按 1.32 行高排版（与渲染端 nameH 口径一致），并预留行间距与进度条高度
        float nameWithExtra = lineH * 1.32f;
        float extraH = (hasSubText ? subH : 0f) + (hasValue ? barH + 2.0f * s : 0f);
        float boxW = Math.Max(1f, itemW - padX * 2f);
        float minTextH = extraH > 0f ? nameWithExtra + extraH : lineH;
        float fullTextH = Math.Min(
            extraH > 0f ? minTextH : Math.Max(lineH, measuredTextHeight),
            itemH);
        float wantIcon = Math.Min(preferredIcon, boxW);
        float maxIcon = itemH - gapY - minTextH;
        float icon = Math.Max(Math.Min(4.0f * s, itemH), Math.Min(wantIcon, maxIcon));
        // 单元格小到连最小图标 + 最小文字都放不下时，进一步压缩图标，优先保证标签一行可读
        if (icon + gapY + minTextH > itemH)
        {
            icon = Math.Max(0f, itemH - gapY - minTextH);
        }
        float availTextH = Math.Max(0f, itemH - icon - gapY);
        float labelH = Math.Min(availTextH, fullTextH);
        float contentH = Math.Min(itemH, icon + gapY + labelH);
        return new WidgetCellContentFit(icon, gapY, labelH, contentH, boxW);
    }
}
