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

/// <summary>
/// Cells 层（规范 v2.1）：单个标准格的显式占用记录，含所属元素索引与所属元素的合并矩形。
/// 格是物理/动画单位（透镜、落点、滚动均以格为准），元素只是叠在格上的视觉/交互单位。
/// </summary>
public readonly record struct WidgetGridCell(
    int Index, int Col, int Row, int OriginCol, int OriginRow, int SpanCols, int SpanRows);

/// <summary>
/// Elements 层（规范 v2.1）：相对「所占格合并矩形」左上角的逻辑像素 x/y/w/h；
/// 随 <c>scale</c> 缩放，不锚定窗口。W/H ≤ 0 表示占满合并矩形剩余宽/高（1 格 1 元素退化情形）。
/// </summary>
public readonly record struct WidgetGridElement(float X, float Y, float W, float H)
{
    /// <summary>默认单元素：占满整个合并矩形，与 v2.0 的逐项绘制完全等价。</summary>
    public static WidgetGridElement Full => new(0f, 0f, 0f, 0f);
}

/// <summary>元素落位结果（物理像素矩形，相对窗口原点；已含滚动偏移）。</summary>
public readonly record struct WidgetElementPlacement(float X, float Y, float W, float H);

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
    /// <summary>元素层落位：每个元素一个 placement（合并矩形）。</summary>
    public IReadOnlyList<WidgetGridPlacement> Placements { get; }
    /// <summary>格层落位：每个被占用的 1×1 标准格一条记录（含所属元素与合并矩形）。</summary>
    public IReadOnlyList<WidgetGridCell> Cells { get; }

    private WidgetGridLayout(int columns, int totalRows, List<WidgetGridPlacement> placements,
        List<WidgetGridCell> cells)
    {
        Columns = columns;
        TotalRows = totalRows;
        Placements = placements;
        Cells = cells;
    }

    public static WidgetGridLayout Empty { get; } =
        new(1, 0, new List<WidgetGridPlacement>(), new List<WidgetGridCell>());

    /// <summary>
    /// 按顺序为每个元素在 columns 列的标准网格中寻找首个可容纳 spanCols×spanRows 的空位（行优先）。
    /// 1×1 元素与行优先顺序铺格完全一致；跨格元素按二维占位表避让，不会重叠。
    /// </summary>
    public static WidgetGridLayout Pack(int columns, IReadOnlyList<WidgetGridSpan>? spans)
    {
        int cols = Math.Max(1, columns);
        int n = spans?.Count ?? 0;
        var placements = new List<WidgetGridPlacement>(n);
        var cells = new List<WidgetGridCell>(n);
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
                {
                    occupied.Add(Key(row + dr, col + dc));
                    cells.Add(new WidgetGridCell(i, col + dc, row + dr, col, row, sc, sr));
                }
            if (row + sr > totalRows) totalRows = row + sr;
        }
        return new WidgetGridLayout(cols, totalRows, placements, cells);
    }

    /// <summary>
    /// 由显式格坐标构造布局（规范 v2.1 声明式对话框 dialogs[] 使用）：
    /// 元素已声明 col/row/spanCols/spanRows，无需行优先 Pack；Cells 层仍按逐格展开。
    /// </summary>
    public static WidgetGridLayout FromPlacements(int columns, IReadOnlyList<WidgetGridPlacement> placements)
    {
        int cols = Math.Max(1, columns);
        var ps = new List<WidgetGridPlacement>(placements.Count);
        var cells = new List<WidgetGridCell>(placements.Count);
        int totalRows = 0;
        foreach (var p in placements)
        {
            ps.Add(p);
            for (int dr = 0; dr < p.SpanRows; dr++)
                for (int dc = 0; dc < p.SpanCols; dc++)
                    cells.Add(new WidgetGridCell(p.Index, p.Col + dc, p.Row + dr,
                        p.Col, p.Row, p.SpanCols, p.SpanRows));
            if (p.Row + p.SpanRows > totalRows) totalRows = p.Row + p.SpanRows;
        }
        return new WidgetGridLayout(cols, totalRows, ps, cells);
    }

    /// <summary>取某元素在场景中的单元格矩形（相对铺格原点，物理像素；已含滚动偏移）。
    /// extX/extY 由宿主的帧基准（WidgetScene.GridPackLeft/Top）给出，不再固定为窗口外延。</summary>
    public static (float X, float Y, float W, float H) RectOf(
        WidgetGridPlacement p, float cellW, float cellH, float extX, float extY, float scrollOffset)
    {
        return (extX + p.Col * cellW, extY + p.Row * cellH - scrollOffset,
            p.SpanCols * cellW, p.SpanRows * cellH);
    }

    /// <summary>
    /// 被拖侧对齐的铺格原点（方案 B）：把「固定格数的标准格网格」贴到显示区的锚定边，
    /// 使拖动左/上边缘时已有元素屏幕位置恒定、新长出的空格落在被拖的左/上侧。
    /// displayLeft/Top/Right/Bottom 为连续显示区四边（画布内物理像素）；
    /// anchorCols/Rows 为按下时锚定的格数（拖动期不随窗口尺寸重算）。
    /// anchorRight/anchorBottom 表示锚定边在右/下（即拖左/上）；否则左上对齐（拖右/下或静止）。
    /// </summary>
    public static (float X, float Y) AnchoredPackOrigin(
        float displayLeft, float displayTop, float displayRight, float displayBottom,
        int anchorCols, int anchorRows, float cellW, float cellH,
        bool anchorRight, bool anchorBottom)
    {
        float x = anchorRight ? displayRight - Math.Max(1, anchorCols) * cellW : displayLeft;
        float y = anchorBottom ? displayBottom - Math.Max(1, anchorRows) * cellH : displayTop;
        return (x, y);
    }

    /// <summary>
    /// 元素层落位（规范 v2.1）：把相对合并矩形的逻辑像素 x/y/w/h 换算为物理像素矩形，
    /// 并夹在合并矩形内。W/H ≤ 0 表示占满剩余宽/高；逻辑像素随 scale 缩放。
    /// 单元格矩形唯一由 <see cref="RectOf"/> 换算，元素不直接锚定窗口坐标。
    /// </summary>
    public static WidgetElementPlacement ElementPlacement(
        WidgetGridPlacement p, WidgetGridElement e,
        float cellW, float cellH, float extX, float extY, float scrollOffset, float scale)
    {
        var (x0, y0, w0, h0) = RectOf(p, cellW, cellH, extX, extY, scrollOffset);
        float s = scale > 0f ? scale : 1f;
        float ex = Math.Clamp(x0 + e.X * s, x0, x0 + w0);
        float ey = Math.Clamp(y0 + e.Y * s, y0, y0 + h0);
        float ew = e.W <= 0f ? Math.Max(0f, x0 + w0 - ex) : Math.Min(e.W * s, Math.Max(0f, x0 + w0 - ex));
        float eh = e.H <= 0f ? Math.Max(0f, y0 + h0 - ey) : Math.Min(e.H * s, Math.Max(0f, y0 + h0 - ey));
        return new WidgetElementPlacement(ex, ey, ew, eh);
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
    /// hasIcon=false 用于纯文本/文本+进度条元素：不预留图标盒与图标间距，内容从单元格顶部起排。
    /// </summary>
    public static WidgetCellContentFit FitCellContent(
        float itemW, float itemH, float preferredIcon, float scale,
        float measuredTextHeight, bool hasSubText, bool hasValue, float padX = 0f,
        bool hasIcon = true, float fontScale = 1f)
    {
        float s = Math.Max(0.5f, scale);
        float fs = Math.Clamp(fontScale, 0.5f, 3f);
        float gapY = hasIcon ? 5.0f * s : 0f;
        float barH = 4.0f * s;
        float subH = 10.5f * s * 1.35f * fs;
        // 与渲染端 elLineH = lineH * elFontScale 同口径：放大字号时行高同步放大，
        // 否则 labelH 小于字形所需高度，DrawText 文本会被裁剪框切掉顶部。
        float lineH = 12.0f * s * 1.34f * fs;
        // 含副文本/进度条时名称行按 1.32 行高排版（与渲染端 nameH 口径一致），并预留行间距与进度条高度。
        // extraH 与渲染端 extraH（barH + 4f*scale）严格同口径，保证内容框高度与绘制高度一致、居中不偏。
        float nameWithExtra = lineH * 1.32f;
        float extraH = (hasSubText ? subH : 0f) + (hasValue ? barH + 4.0f * s : 0f);
        float boxW = Math.Max(1f, itemW - padX * 2f);
        float minTextH = extraH > 0f ? nameWithExtra + extraH : lineH;
        float fullTextH = Math.Min(
            extraH > 0f ? minTextH : Math.Max(lineH, measuredTextHeight),
            itemH);
        float wantIcon = hasIcon ? Math.Min(preferredIcon, boxW) : 0f;
        float maxIcon = itemH - gapY - minTextH;
        float icon = hasIcon ? Math.Max(Math.Min(4.0f * s, itemH), Math.Min(wantIcon, maxIcon)) : 0f;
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
