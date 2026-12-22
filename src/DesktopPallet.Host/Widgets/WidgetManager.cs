using System.Drawing;

namespace DesktopPallet.Host.Widgets;

/// <summary>组件管理左侧的一行组件（由 ResidentHost 依据注册表与配置生成）。</summary>
internal sealed class WidgetManagerItem
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Kind { get; init; } = "";
    public string Version { get; init; } = "";
    public string IsolationTier { get; init; } = "quickjs-vm";
    public bool Enabled { get; init; }
    public int Columns { get; init; } = 3;
    public int Rows { get; init; } = 2;
    /// <summary>该组件在 config 中的实例总数（含已关闭）。</summary>
    public int InstanceCount { get; init; }
    /// <summary>当前正在运行（窗口已创建）的实例数。</summary>
    public int RunningCount { get; init; }
}

/// <summary>组件管理右侧实例管理区的一行实例：状态、占用资源与快速关闭。</summary>
internal sealed class WidgetManagerInstance
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    /// <summary>实例标识信息：文件夹路径或实例短 id。</summary>
    public string Detail { get; init; } = "";
    /// <summary>占用资源信息：脚本 runtime 内存、列×行等。</summary>
    public string Resource { get; init; } = "";
    /// <summary>true = 正在运行；false = 已关闭（配置保留，可再次启动）。</summary>
    public bool Running { get; init; }
}

/// <summary>
/// 组件管理界面的宿主上下文：组件列表、启用切换、新增实例（每次新增启动一个新实例）、
/// 实例列表与快速关闭/启动、脚本宿主总体资源。界面本身不接触注册表与配置文件。
/// </summary>
internal sealed class WidgetManagerContext
{
    public required Func<IReadOnlyList<WidgetManagerItem>> LoadItems { get; init; }
    public required Func<string, IReadOnlyList<WidgetManagerInstance>> LoadInstances { get; init; }
    public required Func<WidgetManagerItem, bool> Toggle { get; init; }
    /// <summary>为组件新增一个实例并立即启动；文件夹类组件（folder-tray）需传入所选文件夹路径。</summary>
    public required Func<WidgetManagerItem, string?, bool> AddInstance { get; init; }
    /// <summary>快速关闭实例（保留配置，可再次启动）。</summary>
    public required Func<string, bool> CloseInstance { get; init; }
    /// <summary>重新启动已关闭的实例。</summary>
    public required Func<string, bool> StartInstance { get; init; }
    /// <summary>共享脚本宿主的总体资源摘要（如「脚本宿主 18.4 MB」）。</summary>
    public Func<string> RuntimeSummary { get; init; } = () => "";
    public Func<int> RejectedCount { get; init; } = () => 0;
}

/// <summary>组件管理窗口布局（物理像素，全部按 DPI 缩放）：左侧组件列表 + 右侧实例管理区。</summary>
internal readonly record struct WidgetManagerLayout(
    RectangleF ComponentBox,
    RectangleF InstanceBox,
    RectangleF Footer,
    RectangleF Rejected,
    float RowHeight,
    int VisibleComponentRows,
    int VisibleInstanceRows,
    float RowPad);

internal static class WidgetManagerLayoutCalc
{
    public const int LogicalWidth = 760;
    public const int LogicalHeight = 452;
    public const float LogicalRowHeight = 66f;

    // 行内控件区（左侧组件行右侧的开关 / 增加托盘按钮）与右侧实例行的状态标签 / 操作按钮
    private const float ControlRightPad = 10f;
    private const float SwitchW = 40f, SwitchH = 22f;
    private const float AddW = 64f, AddH = 22f;
    private const float ActionW = 50f, ActionH = 26f;
    private const float BadgeW = 54f, BadgeH = 22f;
    private const float ControlGap = 8f;

    public static WidgetManagerLayout Compute(int width, int height, float scale, float topOffset = 0f)
    {
        float s = Math.Max(0.5f, scale);
        float mx = 20f * s;
        float top = topOffset + 16f * s;
        float headerH = 20f * s;
        float bottom = 44f * s;
        float listY = top + headerH;
        float listH = Math.Max(1f, height - listY - bottom);
        float gap = 14f * s;
        float leftW = Math.Min(316f * s, Math.Max(1f, (width - mx * 2f - gap) * 0.46f));
        var componentBox = new RectangleF(mx, listY, leftW, listH);
        float instX = componentBox.Right + gap;
        var instanceBox = new RectangleF(instX, listY, Math.Max(1f, width - mx - instX), listH);
        float rowPad = 6f * s;
        float rowH = LogicalRowHeight * s;
        int visibleComp = Math.Max(1, (int)Math.Floor((listH - rowPad * 2f) / rowH));
        int visibleInst = Math.Max(1, (int)Math.Floor((listH - rowPad * 2f) / rowH));
        var footer = new RectangleF(mx + 4f * s, listY + listH + 8f * s, Math.Max(1f, width - mx * 2f - 8f * s), 18f * s);
        var rejected = new RectangleF(mx + 4f * s, footer.Bottom + 1f * s, Math.Max(1f, width - mx * 2f - 8f * s), 16f * s);
        return new WidgetManagerLayout(componentBox, instanceBox, footer, rejected, rowH, visibleComp, visibleInst, rowPad);
    }

    /// <summary>列表行矩形（左侧与右侧各用各的 box；扣除行内边距与 4px 行间距）。</summary>
    public static RectangleF RowRect(RectangleF box, in WidgetManagerLayout layout, int visibleRow, float scale)
    {
        float s = Math.Max(0.5f, scale);
        float pad = layout.RowPad;
        return new RectangleF(
            box.X + pad,
            box.Y + pad + visibleRow * layout.RowHeight,
            Math.Max(1f, box.Width - pad * 2f - 4f * s),
            Math.Max(1f, layout.RowHeight - 4f * s));
    }

    public static RectangleF SwitchRect(RectangleF row, float scale)
    {
        float s = Math.Max(0.5f, scale);
        return new RectangleF(row.Right - ControlRightPad * s - SwitchW * s, row.Y + 8f * s, SwitchW * s, SwitchH * s);
    }

    public static RectangleF AddRect(RectangleF row, float scale)
    {
        float s = Math.Max(0.5f, scale);
        return new RectangleF(row.Right - ControlRightPad * s - AddW * s, row.Y + 34f * s, AddW * s, AddH * s);
    }

    public static RectangleF ActionRect(RectangleF row, float scale)
    {
        float s = Math.Max(0.5f, scale);
        return new RectangleF(row.Right - ControlRightPad * s - ActionW * s, row.Y + (row.Height - ActionH * s) / 2f, ActionW * s, ActionH * s);
    }

    public static RectangleF StateBadgeRect(RectangleF row, float scale)
    {
        float s = Math.Max(0.5f, scale);
        var action = ActionRect(row, scale);
        return new RectangleF(action.X - ControlGap * s - BadgeW * s, row.Y + (row.Height - BadgeH * s) / 2f, BadgeW * s, BadgeH * s);
    }

    /// <summary>左侧组件行文字可用宽度（避开右侧开关与「增加托盘」按钮）。</summary>
    public static float ComponentTextWidth(RectangleF row, float scale)
    {
        float s = Math.Max(0.5f, scale);
        return Math.Max(10f, row.Width - 12f * s - (ControlRightPad * s + AddW * s) - 8f * s);
    }

    /// <summary>右侧实例行文字可用宽度（避开状态标签与操作按钮）。</summary>
    public static float InstanceTextWidth(RectangleF row, float scale)
    {
        float s = Math.Max(0.5f, scale);
        var badge = StateBadgeRect(row, scale);
        return Math.Max(10f, badge.X - 8f * s - (row.X + 12f * s));
    }
}

/// <summary>组件管理界面一帧的绘制状态（由 DialogWindow 在 WM_PAINT 前同步）。</summary>
internal sealed class WidgetManagerScene
{
    // 悬停控件类型（与 DialogWindow 命中结果一致）
    public const int ControlNone = 0;
    public const int ControlSwitch = 1;
    public const int ControlAdd = 2;
    public const int ControlInstanceAction = 3;

    public WidgetManagerLayout Layout { get; set; }
    public List<WidgetManagerItem> Items { get; set; } = new();
    public List<WidgetManagerInstance> Instances { get; set; } = new();
    public int SelectedIndex { get; set; } = -1;
    public int HoverIndex { get; set; } = -1;
    public int ScrollRow { get; set; }
    public int InstanceHover { get; set; } = -1;
    public int InstanceScrollRow { get; set; }
    public int HoverControl { get; set; } = ControlNone;
    public int HoverControlIndex { get; set; } = -1;
    public string Footer { get; set; } = "";
    public string Rejected { get; set; } = "";
    public string Hint { get; set; } = "";
    public string EmptyText { get; set; } = "未检测到已安装的组件";
    public string InstanceEmptyText { get; set; } = "该组件暂无实例，点击「增加托盘」创建";
    public string Runtime { get; set; } = "";
}
