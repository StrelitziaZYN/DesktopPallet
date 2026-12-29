using System.Text.Json;

namespace DesktopPallet.Core.Widgets;


/// <summary>宿主统一渲染的设置表单 schema（manifest.settings）。</summary>
public sealed class WidgetSettingsSchema
{
    /// <summary>设置页状态栏文案（v2.0，可选）；为空时由宿主使用默认文案。</summary>
    public string Status { get; set; } = "";
    public List<WidgetSettingField> Fields { get; set; } = new();
}

/// <summary>设置项定义。</summary>
public sealed class WidgetSettingField
{
    /// <summary>实例存储键名（同一 manifest 内唯一）。</summary>
    public string Key { get; set; } = "";
    /// <summary>toggle | select | multiSelect | number | text | folder | perfItems。</summary>
    public string Type { get; set; } = "toggle";
    /// <summary>perfItems（v2.0）：对应 items(perf) 的排序存储键。</summary>
    public string OrderField { get; set; } = "";
    /// <summary>perfItems（v2.0）：对应 items(perf) 的显隐存储键。</summary>
    public string EnabledField { get; set; } = "";
    public string Label { get; set; } = "";
    public string Help { get; set; } = "";
    /// <summary>默认值（按类型解释：bool 为 "true"/"false"；select 为选项值；text 为文本）。</summary>
    public string Default { get; set; } = "";
    /// <summary>select 静态选项。</summary>
    public List<string> Options { get; set; } = new();
    /// <summary>动态选项源：v1 支持 media.apps（当前有媒体会话的应用）。</summary>
    public string OptionsSource { get; set; } = "";
    /// <summary>
    /// 值的常驻单位后缀（只增不改，框架中立）：如「分钟」。选项值仍为纯数值，
    /// 宿主在渲染 select 当前值时把「数值字段」与本字段（单位字段）拼接为同一行显示。
    /// </summary>
    public string ValueSuffix { get; set; } = "";
}

/// <summary>
/// 声明式对话框（规范 v2.1）：与托盘 <c>ui.primitives</c> 共用「格 + 元素」双层语义。
/// 格（col/row/span）只表达占用与合并，元素（type/bind/action + 格内逻辑像素 x/y/w/h）是视觉/交互单位。
/// 宿主只提供功能区画布，不决策插件内容；组件管理（宿主编辑器）不声明化。
/// </summary>
public sealed class WidgetDialogSpec
{
    /// <summary>对话框 id（同一 manifest 内唯一），如 settings / mediaSource。</summary>
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Status { get; set; } = "";
    /// <summary>功能区格列数（逻辑格，非物理像素）。</summary>
    public int Columns { get; set; } = 4;
    /// <summary>功能区格行数。</summary>
    public int Rows { get; set; } = 3;
    public List<WidgetDialogElement> Elements { get; set; } = new();
}

/// <summary>对话框元素：相对所占格合并矩形的逻辑像素元素（随 scale 缩放，不锚定窗口）。</summary>
public sealed class WidgetDialogElement
{
    /// <summary>text | list | button | input | toggle | progress | image。</summary>
    public string Type { get; set; } = "text";
    /// <summary>格坐标起点（0 基）。</summary>
    public int Col { get; set; }
    public int Row { get; set; }
    /// <summary>占用格数（默认 1×1）。</summary>
    public int SpanCols { get; set; } = 1;
    public int SpanRows { get; set; } = 1;
    /// <summary>设置字段键（复用 WidgetSettingField.key 语义，toggle/input/list）。</summary>
    public string Key { get; set; } = "";
    /// <summary>数据源绑定：media.sessions / selectedApp / folderPath / showHidden / perf.items。</summary>
    public string Bind { get; set; } = "";
    /// <summary>点击回传宿主的命令 id（button）。</summary>
    public string Action { get; set; } = "";
    public string Text { get; set; } = "";
    public string Icon { get; set; } = "";
    public string Help { get; set; } = "";
    /// <summary>相对合并矩形左上角的逻辑像素偏移/尺寸；W/H ≤ 0 表示铺满剩余宽/高。</summary>
    public float X { get; set; }
    public float Y { get; set; }
    public float W { get; set; }
    public float H { get; set; }
}
