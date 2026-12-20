using System.Text.Json.Serialization;

namespace DesktopPallet.Core.Widgets;

/// <summary>
/// widget 自描述信息（dpw_describe 返回）。core 据此注册、去重、决定几何默认值。
/// </summary>
public sealed class WidgetDescriptor
{
    /// <summary>稳定唯一 id，建议反向域名式，如 "sample.clock"。</summary>
    public string Id { get; set; } = "";

    /// <summary>展示名称。</summary>
    public string DisplayName { get; set; } = "";

    /// <summary>组件类型标签：system-resource / local-service / folder 等。</summary>
    public string Kind { get; set; } = "generic";

    /// <summary>实现者声明的 ABI 版本。</summary>
    public int AbiVersion { get; set; } = WidgetAbi.Version;

    /// <summary>声明所需能力位（core 会与自身策略取交集后授予）。</summary>
    public WidgetCapability Capabilities { get; set; } = WidgetCapability.Render;

    /// <summary>建议初始列数。</summary>
    public int Columns { get; set; } = 3;

    /// <summary>建议初始行数。</summary>
    public int Rows { get; set; } = 2;

    /// <summary>建议刷新间隔毫秒；0 表示不自动刷新。</summary>
    public int IntervalMs { get; set; } = 0;

    public WidgetDescriptor Normalize()
    {
        if (string.IsNullOrWhiteSpace(Id)) Id = "widget." + Guid.NewGuid().ToString("N")[..8];
        if (string.IsNullOrWhiteSpace(DisplayName)) DisplayName = Id;
        Columns = Math.Clamp(Columns, 1, 12);
        Rows = Math.Clamp(Rows, 1, 16);
        IntervalMs = Math.Max(0, IntervalMs);
        return this;
    }
}

/// <summary>
/// 一帧渲染数据（dpw_frame 返回）。设计为通用 display-list：
/// core 的同目录外壳负责把 Items 绘制成对齐桌面网格的内容区，
/// widget 只提供数据，不依赖任何渲染实现或窗口句柄。
/// </summary>
public sealed class WidgetFrame
{
    /// <summary>标题栏文本；为空则使用 descriptor.DisplayName。</summary>
    public string Title { get; set; } = "";

    /// <summary>
    /// 标题栏图标别名（由 widget 声明，Core 解析为字形）。为空时 folder 托盘显示文件夹、外部组件显示默认图形。
    /// 例如 "perf" / "monitor" → 性能监视器折线图。
    /// </summary>
    public string Icon { get; set; } = "";

    /// <summary>状态摘要（可选），显示在标题下。</summary>
    public string Status { get; set; } = "";

    /// <summary>内容项列表，按 display-list 顺序绘制。</summary>
    public List<WidgetFrameItem> Items { get; set; } = new();

    /// <summary>
    /// 外框槽位声明（可选）：widget 按 Core 的布局规范（dp.layout）指定某个槽位显示的图标与命令。
    /// Core 只接受规范内槽位（当前仅 "topLeft"），未知槽位忽略；folder 托盘不传。
    /// </summary>
    public List<WidgetFrameSlot> Slots { get; set; } = new();

    /// <summary>非空时点击标题栏向 widget 回传该命令（例如文件夹托盘用 "openFolder"）。</summary>
    public string TitleCommandId { get; set; } = "";

    /// <summary>空列表文案（可选）；为空时外部组件显示「组件暂无内容」。</summary>
    public string EmptyText { get; set; } = "";

    /// <summary>帧序号，core 可用于去重/节流。</summary>
    public long Sequence { get; set; }
}

/// <summary>外框槽位声明：由 widget 指定槽位图标与点击回传命令，Core 负责定位与绘制。</summary>
public sealed class WidgetFrameSlot
{
    /// <summary>槽位名（Core 布局规范内）：topLeft / topRight / bottomLeft / bottomCenter / bottomRight。</summary>
    public string Slot { get; set; } = "";
    /// <summary>图标别名（Core 解析为字形）：back / settings / close / perf 等。</summary>
    public string Icon { get; set; } = "";
    /// <summary>点击槽位时回传给 widget 的命令 id。</summary>
    public string CommandId { get; set; } = "";
    /// <summary>可选的悬停提示文本。</summary>
    public string Tooltip { get; set; } = "";
}

/// <summary>内容区一个条目：图标 + 主文本 + 副文本 + 可选数值。</summary>
public sealed class WidgetFrameItem
{
    public string Text { get; set; } = "";
    public string SubText { get; set; } = "";
    /// <summary>可选图标资源标识（文件名或系统图标别名）；core 解析，widget 不接触 HWND。</summary>
    public string Icon { get; set; } = "";
    /// <summary>可选渲染提示：内容项是否可点击（由 core 结合 Interact 能力位裁决）。</summary>
    public bool Clickable { get; set; } = true;
    /// <summary>可选数值（0..1），用于进度类组件。</summary>
    public double Value { get; set; } = -1;
    /// <summary>点击该条目时回传给 widget 的命令标识。</summary>
    public string CommandId { get; set; } = "";
    /// <summary>悬停提示（可选）：内容区条目在鼠标悬浮时以浮动提示显示详细信息，界面只展示关键数值。</summary>
    public string Tooltip { get; set; } = "";
    /// <summary>
    /// 作用域内条目引用（ABI 3，来自 dp.fs.list() 的 ref）。合法时 Core 将场景条目映射为真实路径，
    /// 复用图标/缩略图、悬停选中、Shell 菜单与文件拖放管线；不合法/缺失则按普通展示项处理。
    /// </summary>
    public string Target { get; set; } = "";

    /// <summary>
    /// 声明式双击动作（ABI 3）：v1 仅 "open"（Core 在 Shell 能力下打开 target 对应真实路径）。
    /// 无 Action 且有 CommandId 的条目维持单击回调语义。
    /// </summary>
    public string Action { get; set; } = "";

    /// <summary>
    /// 预留排版提示字段（保留兼容）：当前渲染端统一走“图标 - 名称 - 数据”网格，
    /// 进度条仅由 Value 是否 >= 0 决定，不解析纯文字布局。
    /// </summary>
    public string Layout { get; set; } = "";
}

/// <summary>
/// Core 定义的外框布局规范：widget 只能通过 frame.Slots 声明规范内的槽位与图标别名，
/// Core 在注入上下文时以 dp.layout 只读下发，并在解析 frame 时据此校验。
/// </summary>
public static class WidgetLayoutSpec
{
    /// <summary>可由 widget 声明的槽位（其余槽位由 Core 固定：topRight=关闭、bottomLeft=设置/路径、bottomCenter=标题、bottomRight=透明度）。</summary>
    public static readonly string[] DeclarableSlots = { "topLeft" };

    /// <summary>规范允许的图标别名（与渲染端 GlyphForIcon 对应）。</summary>
    public static readonly string[] AllowedIcons =
    {
        "back", "chevron", "cpu", "mem", "gpu", "disk", "net", "time", "volume", "battery", "perf", "settings", "service", "gear", "folder"
    };

    public static bool IsDeclarableSlot(string slot)
    {
        if (string.IsNullOrWhiteSpace(slot)) return false;
        for (int i = 0; i < DeclarableSlots.Length; i++)
            if (string.Equals(DeclarableSlots[i], slot, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static bool IsAllowedIcon(string icon)
    {
        if (string.IsNullOrWhiteSpace(icon)) return false;
        for (int i = 0; i < AllowedIcons.Length; i++)
            if (string.Equals(AllowedIcons[i], icon, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}

/// <summary>core 发给 widget 的交互命令（dpw_invoke 入参）。</summary>
public sealed class WidgetCommand
{
    public string Id { get; set; } = "";
    public string Args { get; set; } = "";
}

/// <summary>dpw_invoke / dpw_config 的可选返回。</summary>
public sealed class WidgetResult
{
    public bool Handled { get; set; }
    public string Message { get; set; } = "";
}

/// <summary>
/// 内容区自绘请求（dpw_canvas_draw 入参）。
/// 画布尺寸与主题由 core 下发；坐标原点为内容区左上角，单位为物理像素。
/// 共享内存段由 core 创建，名称为 MapName，布局为 width*height 个预乘 BGRA 像素（每像素 4 字节）。
/// </summary>
public sealed class WidgetCanvasRequest
{
    public int Width { get; set; }
    public int Height { get; set; }
    public double DpiScale { get; set; } = 1.0;
    public string Theme { get; set; } = "system";
    public string MapName { get; set; } = "";
    public long Sequence { get; set; }
}

/// <summary>自绘画布上的可点击区域（画布物理像素坐标）；列表中靠后的优先级更高。</summary>
public sealed class WidgetCanvasHotspot
{
    public int X { get; set; }
    public int Y { get; set; }
    public int W { get; set; }
    public int H { get; set; }
    public string Cmd { get; set; } = "";
}

/// <summary>内容区自绘回复（dpw_canvas_draw 出参）。</summary>
public sealed class WidgetCanvasReply
{
    public bool Ok { get; set; } = true;
    public long Sequence { get; set; }
    /// <summary>画面与上次相同：core 复用上一帧位图，跳过共享内存拷贝。</summary>
    public bool Unchanged { get; set; }
    public List<WidgetCanvasHotspot> Hotspots { get; set; } = new();
    public string Message { get; set; } = "";
}

/// <summary>
/// AOT 友好的 JSON 源生成上下文：所有跨 ABI 的 JSON 都在此登记，
/// 保证 NativeAOT 下无反射序列化。
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(WidgetDescriptor))]
[JsonSerializable(typeof(WidgetFrame))]
[JsonSerializable(typeof(WidgetFrameItem))]
[JsonSerializable(typeof(WidgetFrameSlot))]
[JsonSerializable(typeof(WidgetCommand))]
[JsonSerializable(typeof(WidgetResult))]
[JsonSerializable(typeof(WidgetHostContext))]
[JsonSerializable(typeof(WidgetCanvasRequest))]
[JsonSerializable(typeof(WidgetCanvasHotspot))]
[JsonSerializable(typeof(WidgetCanvasReply))]
public partial class WidgetJsonContext : JsonSerializerContext
{
}
