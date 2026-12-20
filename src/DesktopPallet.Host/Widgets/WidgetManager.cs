using System.Drawing;

namespace DesktopPallet.Host.Widgets;

/// <summary>组件管理列表中的一行（由 ResidentHost 依据注册表与配置生成）。</summary>
internal sealed class WidgetManagerItem
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Kind { get; init; } = "";
    public string Version { get; init; } = "";
    public string IsolationTier { get; init; } = "appcontainer";
    public string Publisher { get; init; } = "";
    public string Fingerprint { get; init; } = "";
    public bool Enabled { get; init; }
    public int Columns { get; init; } = 3;
    public int Rows { get; init; } = 2;
}

/// <summary>
/// 组件管理界面的宿主上下文：列表数据、双击切换（写 config + 触发托盘出现/收起）、未通过校验包数量。
/// 由 ResidentHost 提供，界面本身不接触注册表与配置文件。
/// </summary>
internal sealed class WidgetManagerContext
{
    public required Func<IReadOnlyList<WidgetManagerItem>> LoadItems { get; init; }
    public required Func<WidgetManagerItem, bool> Toggle { get; init; }
    public Func<int> RejectedCount { get; init; } = () => 0;
}

/// <summary>组件管理窗口布局（物理像素，全部按 DPI 缩放）。</summary>
internal readonly record struct WidgetManagerLayout(
    RectangleF ListBox,
    RectangleF Footer,
    RectangleF Rejected,
    float RowHeight,
    int VisibleRows,
    float RowPad);

internal static class WidgetManagerLayoutCalc
{
    public const int LogicalWidth = 480;
    public const int LogicalHeight = 404;
    public const float LogicalRowHeight = 52f;

    public static WidgetManagerLayout Compute(int width, int height, float scale)
    {
        float s = Math.Max(0.5f, scale);
        float mx = 20f * s;
        float top = 16f * s;
        float headerH = 20f * s;
        float bottom = 44f * s;
        float listY = top + headerH;
        float listH = Math.Max(1f, height - listY - bottom);
        var list = new RectangleF(mx, listY, Math.Max(1f, width - mx * 2f), listH);
        float rowPad = 6f * s;
        float rowH = LogicalRowHeight * s;
        int visible = Math.Max(1, (int)Math.Floor((list.Height - rowPad * 2f) / rowH));
        var footer = new RectangleF(mx + 4f * s, list.Bottom + 8f * s, Math.Max(1f, width - mx * 2f - 8f * s), 18f * s);
        var rejected = new RectangleF(mx + 4f * s, footer.Bottom + 1f * s, Math.Max(1f, width - mx * 2f - 8f * s), 16f * s);
        return new WidgetManagerLayout(list, footer, rejected, rowH, visible, rowPad);
    }

    public static RectangleF RowRect(in WidgetManagerLayout layout, int visibleRow, float scale)
    {
        float s = Math.Max(0.5f, scale);
        float pad = layout.RowPad;
        return new RectangleF(
            layout.ListBox.X + pad,
            layout.ListBox.Y + pad + visibleRow * layout.RowHeight,
            Math.Max(1f, layout.ListBox.Width - pad * 2f - 4f * s),
            Math.Max(1f, layout.RowHeight - 4f * s));
    }
}

/// <summary>组件管理界面一帧的绘制状态（由 DialogWindow 在 WM_PAINT 前同步）。</summary>
internal sealed class WidgetManagerScene
{
    public WidgetManagerLayout Layout { get; set; }
    public List<WidgetManagerItem> Items { get; set; } = new();
    public int SelectedIndex { get; set; } = -1;
    public int HoverIndex { get; set; } = -1;
    public int ScrollRow { get; set; }
    public string Footer { get; set; } = "";
    public string Rejected { get; set; } = "";
    public string Hint { get; set; } = "";
    public string EmptyText { get; set; } = "未检测到已安装的组件";
}
