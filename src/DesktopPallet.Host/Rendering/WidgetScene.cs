using System.Drawing;
using DesktopPallet.Core;

namespace DesktopPallet.Host.Rendering;

internal sealed class WidgetSceneItem
{
    public string Name { get; init; } = "";
    public string Path { get; init; } = "";
    public bool IsDirectory { get; init; }
    /// <summary>作用域内真实条目元数据（内置文件夹托盘 / 外部组件带合法 target）；普通展示项为 null。</summary>
    public FolderEntry? Entry { get; init; }
    /// <summary>外部组件条目是否带合法 target（映射为真实路径，复用图标/选中/Shell 菜单/拖放）。</summary>
    public bool HasTarget { get; init; }
    /// <summary>外部组件声明式双击动作（当前仅 "open"）。</summary>
    public string Action { get; init; } = "";

    // ---- 外部组件（WidgetFrame）扩展字段；文件夹托盘保持默认值，绘制行为不变 ----
    public string SubText { get; init; } = "";
    public string IconKey { get; init; } = "";
    public double Value { get; init; } = -1;
    public string CommandId { get; init; } = "";
    /// <summary>悬停提示文本（悬浮时由渲染端绘制浮动提示框）。</summary>
    public string Tooltip { get; init; } = "";
}

/// <summary>一帧托盘绘制所需的全部状态（物理像素坐标）。</summary>
internal sealed class WidgetScene
{
    public int Width { get; set; }
    public int Height { get; set; }
    public float Scale { get; set; } = 1f;
    /// <summary>托盘背景不透明度（0.2–1.0）；只影响底板 alpha，不影响文字与图标。</summary>
    public float BackgroundOpacity { get; set; } = (float)WidgetLimits.DefaultBackgroundOpacity;
    public bool IsLight { get; set; } = true;
    public byte AccentR { get; set; } = 0;
    public byte AccentG { get; set; } = 0x67;
    public byte AccentB { get; set; } = 0xC0;

    public string Title { get; set; } = "";
    /// <summary>标题栏图标别名（widget 声明），Core 解析为 Segoe 字形；空串表示文件夹托盘。</summary>
    public string TitleIcon { get; set; } = "";
    /// <summary>左上角槽位（widget 通过 frame.Slots 声明）：图标别名、回传命令；空图标表示不显示。</summary>
    public string TopLeftIcon { get; set; } = "";
    public string TopLeftCmd { get; set; } = "";
    public string TopLeftTooltip { get; set; } = "";
    public bool TopLeftVisible { get; set; }
    /// <summary>外部组件状态摘要（可选）；文件夹托盘为空。</summary>
    public string Status { get; set; } = "";

    // ---- 内容区自绘（ABI 2，WidgetCapability.Canvas）----
    /// <summary>true 时内容区只绘制 CanvasPixels（拉伸到当前显示区矩形），忽略 Items。</summary>
    public bool CanvasMode { get; set; }
    /// <summary>预乘 BGRA 像素（CanvasPixelWidth × CanvasPixelHeight × 4）；null 表示首帧未就绪。</summary>
    public byte[]? CanvasPixels { get; set; }
    public int CanvasPixelWidth { get; set; }
    public int CanvasPixelHeight { get; set; }
    public DesktopMetrics Metrics { get; set; } = new(48, 112, 147, "default");
    public int Columns { get; set; } = 3;
    public int Rows { get; set; } = 4;

    /// <summary>显示区（文件夹内容网格）在窗口内的左上角 = 四边 2/5 格外延。</summary>
    public int ExtX { get; set; }
    public int ExtY { get; set; }

    /// <summary>显示区网格矩形（物理像素）：从 (ExtX, ExtY) 起，尺寸 = 列×格宽 × 行×格高。</summary>
    public RectangleF DisplayRect => new(ExtX, ExtY, GridWidth, GridHeight);

    public int GridWidth { get; set; }
    public int GridHeight { get; set; }
    public int IconSize { get; set; } = 48; // 物理像素

    public float ScrollOffset { get; set; }
    public float MaxScroll { get; set; }
    public int HoverIndex { get; set; } = -1;
    public int SelectedIndex { get; set; } = -1;
    /// <summary>最近一次鼠标在窗口客户区的位置（物理像素）；tooltip 以鼠标为锚点显示紧凑距离。</summary>
    public int PointerX { get; set; } = -1;
    public int PointerY { get; set; } = -1;
    /// <summary>外部组件条目拖动排序：源索引与目标索引（-1 表示未在拖动）。Core 只做命中检测，顺序由 widget 维护。</summary>
    public int DragFromIndex { get; set; } = -1;
    public int DragToIndex { get; set; } = -1;

    /// <summary>外延工具区交互状态：TrayButton 常量。</summary>
    public int HoverButton { get; set; } = TrayButton.None;
    public int PressedButton { get; set; } = TrayButton.None;
    public bool OpacityPopoverOpen { get; set; }
    public bool OpacitySliderActive { get; set; }

    /// <summary>拖拽文件经过本托盘时的落点高亮。</summary>
    public bool DropHighlight { get; set; }

    public bool IsEmpty { get; set; }
    public string EmptyText { get; set; } = "此文件夹为空";

    public List<WidgetSceneItem> Items { get; set; } = new();
}
