using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DesktopPallet.Core.Widgets;

/// <summary>
/// 官方插件规范 v2 —— 纯声明式 UI（manifest.ui）。
/// 宿主按原语把 manifest 声明直接编译为 display-list 帧；v2 起仅支持声明式插件（不再支持脚本入口）。
/// </summary>
public sealed class WidgetUiSpec
{
    /// <summary>默认标题；为空时取 manifest.name。</summary>
    public string Title { get; set; } = "";
    /// <summary>标题图标别名（规范图标集，见 WidgetLayoutSpec.AllowedIcons）。</summary>
    public string Icon { get; set; } = "";
    /// <summary>无内容时的占位文案。</summary>
    public string EmptyText { get; set; } = "";
    /// <summary>
    /// 存在条目但全部被隐藏过滤跳过时的占位文案（v1.3，可选）；为空时回退 EmptyText。
    /// </summary>
    public string EmptyTextHidden { get; set; } = "";
    /// <summary>
    /// 点击标题栏回传给宿主的命令（v1.3，可选）；当前仅支持 "openFolder"（Shell 能力下打开实例文件夹）。
    /// </summary>
    public string TitleCommand { get; set; } = "";
    /// <summary>常态帧的默认状态栏文案（v2.0，可选）。</summary>
    public string Status { get; set; } = "";
    /// <summary>区 7 左下角设置入口是否显示（v2.5，可选，默认 true）；无设置项时声明 false 隐藏。</summary>
    public bool? ShowSettingsButton { get; set; }
    /// <summary>内容原语列表，按顺序铺入功能区网格（每项占一格）。</summary>
    public List<WidgetPrimitiveDef> Primitives { get; set; } = new();
    /// <summary>
    /// 图标内嵌角标（v2.2，可选）：键为图标别名，值为字形与文字/文字键；
    /// 宿主按表渲染，不内置任何插件专属图标绘制逻辑。
    /// </summary>
    public Dictionary<string, WidgetIconBadgeSpec>? IconBadges { get; set; }
}

/// <summary>图标内嵌角标声明：字形码点 + 文字（或 texts 键）。</summary>
public sealed class WidgetIconBadgeSpec
{
    /// <summary>Segoe MDL2 十六进制码点（如 "E950" 或 "glyph:E950"）；为空时沿用图标别名解析。</summary>
    public string Glyph { get; set; } = "";
    /// <summary>角标文字在 manifest.texts 中的键（优先于 Text）。</summary>
    public string TextKey { get; set; } = "";
    /// <summary>角标直接文本（TextKey 为空时使用）。</summary>
    public string Text { get; set; } = "";
}

/// <summary>
/// 内容原语定义（v1）：条目网格 / 媒体 / 按钮 / 数值 / 进度 / 文本。
/// </summary>
public sealed class WidgetPrimitiveDef
{
    /// <summary>items | media | button | value | progress | text。</summary>
    public string Type { get; set; } = "items";
    /// <summary>items 的数据源：fs（作用域文件）/ perf（系统指标）/ media（媒体会话）/ static（内联条目）。</summary>
    public string Source { get; set; } = "";
    /// <summary>按钮/数值/进度/文本的显示文本。</summary>
    public string Text { get; set; } = "";
    /// <summary>图标别名（规范图标集）。</summary>
    public string Icon { get; set; } = "";
    /// <summary>悬停提示。</summary>
    public string Tooltip { get; set; } = "";
    /// <summary>按钮命令 id（点击时回传并执行）。</summary>
    public string Command { get; set; } = "";
    /// <summary>value/progress 的 perf 字段路径，如 cpuPercent、memory.usedPercent。</summary>
    public string Field { get; set; } = "";
    /// <summary>value/progress 的单位后缀（如 %）。</summary>
    public string Unit { get; set; } = "";
    /// <summary>items(fs) 的默认双击动作（v1 仅 open）。</summary>
    public string Action { get; set; } = "open";
    /// <summary>
    /// items(perf) 的排序存储键（v2.0，可选）：实例存储中保存指标 id 的 JSON 数组；
    /// 声明后设置页拖拽排序（reorder:from:to）写回该键，渲染按保存顺序排列（新指标追加到末尾）。
    /// </summary>
    public string OrderField { get; set; } = "";
    /// <summary>
    /// items(perf) 的显隐存储键（v2.0，可选）：实例存储中保存 { 指标 id: bool } 对象；
    /// 值为 false 的指标不显示。与 settings.fields[].type=perfItems 配合实现逐项开关。
    /// </summary>
    public string EnabledField { get; set; } = "";
    /// <summary>
    /// items(fs) 的隐藏过滤开关键（v1.3，可选）：引用 settings.fields[] 中 type=toggle 的 key；
    /// 该开关为关或未设置时跳过具有 Hidden 属性的条目。
    /// </summary>
    public string HiddenField { get; set; } = "";
    /// <summary>静态进度/数值（progress 为 0..1）。</summary>
    public double Value { get; set; } = -1;
    /// <summary>items(static) 的内联条目。</summary>
    public List<WidgetDeclarativeItem> Items { get; set; } = new();
    /// <summary>占用功能区标准单元格列数（默认 1）。</summary>
    public int SpanCols { get; set; } = 1;
    /// <summary>占用功能区标准单元格行数（默认 1）。</summary>
    public int SpanRows { get; set; } = 1;
    /// <summary>元素内容在所占单元格内的九宫格锚点（默认 topCenter）。</summary>
    public string CellAnchor { get; set; } = WidgetLayoutSpec.DefaultCellAnchor;
    /// <summary>原语产出的全部条目统一声明的动画（v2.3，可选）；如 rotate/marquee/pulse。</summary>
    public WidgetAnimSpec? Anim { get; set; }
    /// <summary>
    /// 原语浮层元素（v2.5，可选）：叠加在原语产出条目之上的通用交互/展示元素，
    /// 以相对合并矩形的分数坐标定位；宿主只做通用落位与命令回传，不识别插件语义。
    /// </summary>
    public List<WidgetPrimitiveOverlay>? Overlay { get; set; }
}

/// <summary>原语浮层元素声明（相对条目合并矩形的通用元素）。</summary>
public sealed class WidgetPrimitiveOverlay
{
    /// <summary>图标别名（规范别名或 glyph:XXXX）。</summary>
    public string Icon { get; set; } = "";
    /// <summary>可选文本（非空时随图标一起显示）。</summary>
    public string Text { get; set; } = "";
    /// <summary>点击回传的命令 id；非空表示该浮层元素可交互。</summary>
    public string CommandId { get; set; } = "";
    /// <summary>元素内容在自身矩形内的九宫格锚点（默认 center）。</summary>
    public string CellAnchor { get; set; } = "center";
    /// <summary>坐标单位：cell（相对合并矩形分数 0..1）或 px（逻辑像素）。默认 cell。</summary>
    public string Units { get; set; } = "cell";
    public float X { get; set; }
    public float Y { get; set; }
    public float W { get; set; }
    public float H { get; set; }
}

/// <summary>原语级动画声明：宿主只按 type 套用通用变换，不识别插件语义。</summary>
public sealed class WidgetAnimSpec
{
    /// <summary>动画类型：rotate（绕中心旋转，speed 为度/拍）、marquee（横向循环，speed 为相位/拍）、pulse（呼吸）。</summary>
    public string Type { get; set; } = "";
    /// <summary>每拍推进量。省略时取宿主默认（rotate 0.6、marquee 1/240）。</summary>
    public double? Speed { get; set; }
    /// <summary>是否运行；false 时相位冻结。省略时恒为 true。</summary>
    public bool? Running { get; set; }
}

/// <summary>声明式静态条目。</summary>
public sealed class WidgetDeclarativeItem
{
    public string Text { get; set; } = "";
    public string SubText { get; set; } = "";
    public string Icon { get; set; } = "";
    public double Value { get; set; } = -1;
    public string CommandId { get; set; } = "";
    public string Tooltip { get; set; } = "";
    /// <summary>占用功能区标准单元格列数；未声明（null）时继承原语级声明，声明后覆盖（合法范围 [1,12]）。</summary>
    public int? SpanCols { get; set; }
    /// <summary>占用功能区标准单元格行数；未声明（null）时继承原语级声明，声明后覆盖（合法范围 [1,16]）。</summary>
    public int? SpanRows { get; set; }
    /// <summary>元素内容在所占单元格内的九宫格锚点；未声明/为空时继承原语级声明（默认 topCenter）。</summary>
    public string? CellAnchor { get; set; }
    /// <summary>条目级动画声明（v2.3，可选）：覆盖原语级 anim。</summary>
    public WidgetAnimSpec? Anim { get; set; }
}
/// <summary>插件开放区（8 区模型中的 2 上边 / 5 右下 / 8 左边）声明。</summary>
public sealed class WidgetZoneSpec
{
    public string Icon { get; set; } = "";
    public string CommandId { get; set; } = "";
    public string Tooltip { get; set; } = "";
    /// <summary>
    /// 上外延区按钮组（仅 top 区有效）：按列表顺序水平居中固定在上外延带顶部中央。
    /// 声明后忽略本层的 Icon / CommandId / Tooltip（改用组内各项）。
    /// </summary>
    public List<WidgetZoneButton>? Buttons { get; set; }
}

/// <summary>上外延区按钮组中的单个按钮。</summary>
public sealed class WidgetZoneButton
{
    /// <summary>图标别名（规范图标集）。</summary>
    public string Icon { get; set; } = "";
    /// <summary>点击回传给插件的命令 id。</summary>
    public string CommandId { get; set; } = "";
    /// <summary>悬停提示（可选）。</summary>
    public string Tooltip { get; set; } = "";
}
