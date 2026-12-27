using System.Drawing;
using DesktopPallet.Core;
using DesktopPallet.Host.Rendering;

namespace DesktopPallet.Host.Widgets;

/// <summary>组件管理左侧的一行组件（由 ResidentHost 依据注册表与配置生成）。</summary>
internal sealed class WidgetManagerItem
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Kind { get; init; } = "";
    public string Version { get; init; } = "";
    public string IsolationTier { get; init; } = "declarative-host";
    public bool Enabled { get; init; }
    public int Columns { get; init; } = 3;
    public int Rows { get; init; } = 2;
    /// <summary>该组件在 config 中的实例总数（含已关闭）。</summary>
    public int InstanceCount { get; init; }
    /// <summary>当前正在运行（窗口已创建）的实例数。</summary>
    public int RunningCount { get; init; }
    /// <summary>能力预览文本（capabilities 字段的可读名称；仅展示，不做运行时门控）。</summary>
    public string CapabilityText { get; init; } = "";
    /// <summary>「详情」悬浮提示：能力清单、版本与隔离档位等，鼠标悬浮在详情图标上时显示。</summary>
    public string DetailTip { get; init; } = "";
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
/// 组件管理界面的宿主上下文（<see cref="HostActions"/> 的视图）：组件列表、启用切换、
/// 新增实例（每次新增启动一个新实例）、实例列表与快速关闭/启动、脚本宿主总体资源。
/// 操作实现只存在于 HostActions.AsManagerView()，界面本身不接触注册表与配置文件。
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
    /// <summary>共享宿主运行时资源摘要（v2.0 起无脚本宿主，通常为空）。</summary>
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
    /// <summary>窗口尺寸由 8 区外延模型给出：7×3 格功能区 + 四边 2/5 格外延 = 874×559 @96dpi；
    /// 左栏「已检测到的组件」占 3 行×3 列，右栏「实例管理」占 3 行×4 列。</summary>
    public static int LogicalWidth(DesktopMetrics metrics) => ExtWindowLayout.FrameWidth(metrics, 7);
    public static int LogicalHeight(DesktopMetrics metrics) => ExtWindowLayout.FrameHeight(metrics, 3);
    public const int VisibleRows = 3;

    // 行内控件区（左侧组件行右侧的开关 / 增加托盘按钮）与右侧实例行的状态标签 / 操作按钮
    private const float ControlRightPad = 10f;
    private const float SwitchW = 36f, SwitchH = 20f;
    private const float AddW = 62f, AddH = 22f;
    private const float ActionW = 50f, ActionH = 26f;
    private const float BadgeW = 54f, BadgeH = 22f;
    private const float ControlGap = 8f;
    private const float ControlRowGap = 6f;   // 开关行与「增加托盘」行之间的纵向间隔
    private const float DetailIconSize = 14f; // 组件名下方「详情」圆形感叹号图标直径
    private const float DetailIconGap = 6f;   // 文字与详情图标之间的横向间隔
    private const float SwitchGroupW = SwitchW + 6f + AddW; // 保留旧常量：实例行状态标签未使用

    /// <summary>
    /// 8 区外延布局：功能区 = 3 行×7 列，左栏占列 0–2（3×3 格）、右栏占列 3–6（3×4 格），
    /// 栏间分隔线落在列 3 界 x=381；3 行均匀铺满标题与状态栏之间的可用高度。
    /// 内容全部落在功能区内部。
    /// </summary>
    public static WidgetManagerLayout Compute(int width, int height, float chromeScale, DesktopMetrics metrics, float topOffset = 0f)
    {
        float s = Math.Max(0.5f, chromeScale);
        var fn = ExtWindowLayout.FunctionRect(width, height, metrics);
        float colW = Math.Max(1, metrics.CellWidth);
        float leftX = fn.X + 8f * s;
        float leftW = 3f * colW - 16f * s;
        float rightX = fn.X + 3f * colW + 8f * s;
        float rightW = 4f * colW - 16f * s;
        float headerH = 36f * s;
        float footerH = 40f * s;
        float listY = fn.Y + headerH;
        float listH = Math.Max(1f, fn.Height - headerH - footerH);
        float rowH = listH / VisibleRows;
        var componentBox = new RectangleF(leftX, listY, Math.Max(1f, leftW), listH);
        var instanceBox = new RectangleF(rightX, listY, Math.Max(1f, rightW), listH);
        var footer = new RectangleF(fn.X + 16f * s, fn.Bottom - 36f * s, Math.Max(1f, fn.Width - 32f * s), 18f * s);
        var rejected = new RectangleF(footer.X, footer.Bottom + 2f * s, footer.Width, 16f * s);
        return new WidgetManagerLayout(componentBox, instanceBox, footer, rejected, rowH, VisibleRows, VisibleRows, 0f);
    }

    /// <summary>列表行矩形：3 行均匀分布，行框高 = 行高 − 10×scale。</summary>
    public static RectangleF RowRect(RectangleF box, in WidgetManagerLayout layout, int visibleRow, float scale)
    {
        float s = Math.Max(0.5f, scale);
        return new RectangleF(
            box.X,
            box.Y + visibleRow * layout.RowHeight,
            Math.Max(1f, box.Width),
            Math.Max(1f, layout.RowHeight - 10f * s));
    }

    /// <summary>右侧控件列宽度：开关与「增加托盘」两行共用右对齐列。</summary>
    private const float ControlColW = AddW; // 62：最大控件宽

    /// <summary>右侧控件列：三行（状态 / 开关 / 增加托盘）纵向堆叠并整体垂直居中。</summary>
    private const float StatusH = 16f;
    private const float StatusGap = 2f;
    private const float StackH = StatusH + StatusGap + SwitchH + ControlRowGap + AddH; // 16+2+20+6+22 = 66

    private static float StackTop(RectangleF row, float scale)
    {
        float s = Math.Max(0.5f, scale);
        return row.Y + Math.Max(0f, (row.Height - StackH * s) / 2f);
    }

    /// <summary>运行状态行（运行中 / 已关闭）：右对齐，控件列第一行。</summary>
    public static RectangleF StatusRect(RectangleF row, float scale)
    {
        float s = Math.Max(0.5f, scale);
        return new RectangleF(row.Right - ControlRightPad * s - ControlColW * s, StackTop(row, scale),
            ControlColW * s, StatusH * s);
    }

    /// <summary>启用开关：控件列第二行（状态行下方），右对齐。</summary>
    public static RectangleF SwitchRect(RectangleF row, float scale)
    {
        float s = Math.Max(0.5f, scale);
        float y = StackTop(row, scale) + (StatusH + StatusGap) * s;
        return new RectangleF(row.Right - ControlRightPad * s - SwitchW * s, y, SwitchW * s, SwitchH * s);
    }

    /// <summary>「增加托盘」按钮：控件列第三行（开关下方），右对齐。</summary>
    public static RectangleF AddRect(RectangleF row, float scale)
    {
        float s = Math.Max(0.5f, scale);
        float y = StackTop(row, scale) + (StatusH + StatusGap + SwitchH + ControlRowGap) * s;
        return new RectangleF(row.Right - ControlRightPad * s - AddW * s, y, AddW * s, AddH * s);
    }

    /// <summary>组件行的「详情」图标（圆形感叹号）：小字（版本/档位）行末，右对齐；仅悬浮，不做点击命中。</summary>
    public static RectangleF DetailIconRect(RectangleF row, float scale)
    {
        float s = Math.Max(0.5f, scale);
        float textX = row.X + 12f * s;
        float subY = row.Y + (row.Height - 46f * s) / 2f + 22f * s;
        float textW = ComponentTextWidth(row, scale);
        return new RectangleF(textX + textW - DetailIconSize * s, subY + 1f * s,
            DetailIconSize * s, DetailIconSize * s);
    }

    /// <summary>组件行详情图标所在的小热区（含图标周边，便于悬浮触发 tooltip）。</summary>
    public static RectangleF DetailHitRect(RectangleF row, float scale)
    {
        float s = Math.Max(0.5f, scale);
        var icon = DetailIconRect(row, scale);
        return new RectangleF(icon.X - 4f * s, icon.Y - 4f * s, icon.Width + 8f * s, icon.Height + 8f * s);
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

    /// <summary>左侧组件行文字可用宽度：避开右侧整列控件（状态 / 开关 / 增加托盘）的横向空间。</summary>
    public static float ComponentTextWidth(RectangleF row, float scale)
    {
        float s = Math.Max(0.5f, scale);
        return Math.Max(10f, row.Width - 12f * s - (ControlRightPad * s + ControlColW * s) - 8f * s);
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
    /// <summary>处于悬浮状态的「详情」图标所属组件索引（-1 无）。</summary>
    public int HoverDetailIndex { get; set; } = -1;
    /// <summary>当前要绘制的详情提示文本（非空时在详情图标下方绘制提示卡片）。</summary>
    public string DetailTooltip { get; set; } = "";
    /// <summary>详情提示卡片的锚点（详情图标的物理像素矩形）。</summary>
    public RectangleF DetailTooltipAnchor { get; set; }
}
