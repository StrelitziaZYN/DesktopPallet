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

/// <summary>
/// 插件规范校验器（--lint 与加载期共用）。只做静态规则校验，不做签名/信任检查。
/// </summary>
public static class WidgetSpecLinter
{
    private static readonly Regex IdPattern = new(@"^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.Compiled);
    private static readonly Regex VersionPattern = new(@"^\d+\.\d+(\.\d+)?([-+][0-9A-Za-z.-]+)?$", RegexOptions.Compiled);
    private static readonly string[] PrimitiveTypes = { "items", "media", "media-control", "button", "value", "progress", "text" };
    private static readonly string[] ItemSources = { "fs", "perf", "media", "static" };
    private static readonly string[] SettingTypes = { "toggle", "select", "multiSelect", "number", "text", "folder", "perfItems" };
    private static readonly string[] TitleCommands = { "openFolder" };
    private static readonly string[] ZoneKeys = { "top", "bottomRight", "left", "right" };
    private static readonly string[] DialogElementTypes =
        { "text", "list", "button", "input", "toggle", "progress", "image" };
    private static readonly string[] DialogBinds =
        { "media.sessions", "selectedApp", "folderPath", "showHidden", "perf.items" };

    /// <summary>校验一个解析后的 manifest，返回错误列表（空 = 通过）。</summary>
    public static List<string> Validate(WidgetPackageManifest m)
    {
        var errors = new List<string>();
        if (m == null) { errors.Add("manifest is null"); return errors; }

        if (string.IsNullOrWhiteSpace(m.Id)) errors.Add("id: 必填且非空");
        else if (!IdPattern.IsMatch(m.Id)) errors.Add($"id: '{m.Id}' 只允许字母/数字/点/下划线/连字符，且以字母或数字开头");
        if (string.IsNullOrWhiteSpace(m.Name)) errors.Add("name: 必填且非空");
        if (string.IsNullOrWhiteSpace(m.Version)) errors.Add("version: 必填");
        else if (!VersionPattern.IsMatch(m.Version)) errors.Add($"version: '{m.Version}' 不符合 x.y.z 形式");
        if (m.MinCoreAbi < 1 || m.MinCoreAbi > WidgetAbi.Version)
            errors.Add($"minCoreAbi: {m.MinCoreAbi} 超出 [1, {WidgetAbi.Version}]");
        if (m.Columns < 1 || m.Columns > 12) errors.Add($"columns: {m.Columns} 超出 [1, 12]");
        if (m.Rows < 1 || m.Rows > 16) errors.Add($"rows: {m.Rows} 超出 [1, 16]");
        if (m.IntervalMs < 0) errors.Add("intervalMs: 不能为负");

        int knownBits = 0;
        foreach (WidgetCapability c in Enum.GetValues<WidgetCapability>())
            knownBits |= (int)c;
        if (((int)m.Capabilities & ~knownBits) != 0)
            errors.Add($"capabilities: 含未定义能力位 0x{(int)m.Capabilities & ~knownBits:X}");

        // 规范 v2.0：仅支持声明式插件；保留 entry 仅为识别并拒绝旧脚本包。
        if (!string.IsNullOrWhiteSpace(m.Entry))
            errors.Add("entry: 本版本核心不支持脚本入口（仅支持声明式插件，entry 必须为空）");
        if (m.Ui == null)
            errors.Add("ui: 声明式插件必须声明 ui.primitives");
        else
            ValidateUi(m, errors);

        if (m.Settings != null) ValidateSettings(m, errors);
        if (m.Zones != null && m.Zones.Count > 0) ValidateZones(m, errors);
        if (m.Dialogs != null && m.Dialogs.Count > 0) ValidateDialogs(m, errors);
        ValidateProvider(m.Provider, errors);
        if (!string.IsNullOrWhiteSpace(m.ShowDialogSpec))
        {
            bool found = false;
            if (m.Dialogs != null)
                foreach (var d in m.Dialogs)
                    if (d != null && string.Equals(d.Id, m.ShowDialogSpec.Trim(), StringComparison.OrdinalIgnoreCase))
                    { found = true; break; }
            if (!found) errors.Add($"showDialogSpec: 未声明 id 为 '{m.ShowDialogSpec}' 的对话框");
        }
        return errors;
    }

    private static void ValidateUi(WidgetPackageManifest m, List<string> errors)
    {
        var ui = m.Ui!;
        if (!string.IsNullOrWhiteSpace(ui.Icon) && !WidgetLayoutSpec.IsAllowedIcon(ui.Icon))
            errors.Add($"ui.icon: 未知图标别名 '{ui.Icon}'");
        if (!string.IsNullOrWhiteSpace(ui.TitleCommand)
            && Array.IndexOf(TitleCommands, ui.TitleCommand.Trim()) < 0)
            errors.Add($"ui.titleCommand: 未知标题命令 '{ui.TitleCommand}'（允许：{string.Join("/", TitleCommands)}）");
        ValidateCommandId("ui.titleCommand", ui.TitleCommand, errors);
        if (ui.Primitives == null || ui.Primitives.Count == 0)
        {
            errors.Add("ui.primitives: 至少声明一个内容原语");
            return;
        }
        for (int i = 0; i < ui.Primitives.Count; i++)
        {
            var p = ui.Primitives[i];
            string at = $"ui.primitives[{i}]";
            if (p == null) { errors.Add($"{at}: 不能为空"); continue; }
            string type = (p.Type ?? "").Trim();
            if (Array.IndexOf(PrimitiveTypes, type) < 0)
            {
                errors.Add($"{at}.type: 未知类型 '{p.Type}'（允许：{string.Join("/", PrimitiveTypes)}）");
                continue;
            }
            if (!string.IsNullOrWhiteSpace(p.Icon) && !WidgetLayoutSpec.IsAllowedIcon(p.Icon))
                errors.Add($"{at}.icon: 未知图标别名 '{p.Icon}'");
            ValidateCommandId($"{at}.command", p.Command, errors);
            ValidateLayout(at, p.SpanCols, p.SpanRows, p.CellAnchor, errors);
            if (p.Overlay != null)
            {
                for (int k = 0; k < p.Overlay.Count; k++)
                {
                    var o = p.Overlay[k];
                    string oat = $"{at}.overlay[{k}]";
                    if (o == null) { errors.Add($"{oat}: 不能为空"); continue; }
                    if (!string.IsNullOrWhiteSpace(o.Icon) && !WidgetLayoutSpec.IsAllowedIcon(o.Icon))
                        errors.Add($"{oat}.icon: 未知图标别名 '{o.Icon}'");
                    if (!string.IsNullOrWhiteSpace(o.CellAnchor)
                        && !WidgetLayoutSpec.IsAllowedCellAnchor(o.CellAnchor))
                        errors.Add($"{oat}.cellAnchor: 未知锚点 '{o.CellAnchor}'");
                    string units = (o.Units ?? "").Trim().ToLowerInvariant();
                    if (units.Length > 0 && units != "cell" && units != "px")
                        errors.Add($"{oat}.units: 仅支持 cell / px");
                    ValidateCommandId($"{oat}.commandId", o.CommandId, errors);
                }
            }
            if (p.Items != null)
            {
                for (int j = 0; j < p.Items.Count; j++)
                {
                    var it = p.Items[j];
                    if (it == null) continue;
                    ValidateCommandId($"{at}.items[{j}].commandId", it.CommandId, errors);
                    ValidateLayout($"{at}.items[{j}]", it.SpanCols, it.SpanRows, it.CellAnchor, errors);
                }
            }
            switch (type)
            {
                case "items":
                {
                    string src = (p.Source ?? "").Trim().ToLowerInvariant();
                    if (Array.IndexOf(ItemSources, src) < 0)
                    {
                        errors.Add($"{at}.source: 未知数据源 '{p.Source}'（允许：{string.Join("/", ItemSources)}）");
                        break;
                    }
                    if (src == "static" && (p.Items == null || p.Items.Count == 0))
                        errors.Add($"{at}.items: static 数据源必须提供 items");
                    if (src == "fs" && (m.Capabilities & WidgetCapability.File) == 0)
                        errors.Add($"{at}: fs 数据源需要声明 File 能力位");
                    if (src == "perf" && (m.Capabilities & WidgetCapability.Performance) == 0)
                        errors.Add($"{at}: perf 数据源需要声明 Performance 能力位");
                    if (src == "media" && (m.Capabilities & WidgetCapability.Media) == 0)
                        errors.Add($"{at}: media 数据源需要声明 Media 能力位");
                    if (src == "fs" && !string.IsNullOrWhiteSpace(p.Action)
                        && !string.Equals(p.Action, "open", StringComparison.OrdinalIgnoreCase))
                        errors.Add($"{at}.action: v1 仅支持 open");
                    if ((!string.IsNullOrWhiteSpace(p.OrderField) || !string.IsNullOrWhiteSpace(p.EnabledField)) && src != "perf")
                        errors.Add($"{at}: orderField / enabledField 仅 items.source=perf 支持");
                    if (!string.IsNullOrWhiteSpace(p.HiddenField))
                    {
                        if (src != "fs")
                        {
                            errors.Add($"{at}.hiddenField: 仅 items.source=fs 支持");
                        }
                        else
                        {
                            WidgetSettingField? toggle = null;
                            if (m.Settings?.Fields != null)
                            {
                                foreach (var f in m.Settings.Fields)
                                {
                                    if (f != null && string.Equals(f.Key, p.HiddenField.Trim(), StringComparison.OrdinalIgnoreCase))
                                    {
                                        toggle = f;
                                        break;
                                    }
                                }
                            }
                            if (toggle == null)
                                errors.Add($"{at}.hiddenField: settings.fields 中不存在键 '{p.HiddenField}'");
                            else if (!string.Equals((toggle.Type ?? "").Trim(), "toggle", StringComparison.OrdinalIgnoreCase))
                                errors.Add($"{at}.hiddenField: 引用的设置项 '{p.HiddenField}' 必须为 toggle 类型");
                        }
                    }
                    break;
                }
                case "media":
                case "media-control":
                    if ((m.Capabilities & WidgetCapability.Media) == 0)
                        errors.Add($"{at}: {type} 原语需要声明 Media 能力位");
                    break;
                // 保留：media-control 的布局字段由引擎按实例网格自行决定，不继承原语级 span
                case "button":
                    if (string.IsNullOrWhiteSpace(p.Command))
                        errors.Add($"{at}.command: button 必须声明命令");
                    break;
                case "value":
                case "progress":
                    if (string.IsNullOrWhiteSpace(p.Field))
                        errors.Add($"{at}.field: {type} 必须声明 perf 字段路径");
                    if ((m.Capabilities & WidgetCapability.Performance) == 0)
                        errors.Add($"{at}: {type} 原语需要声明 Performance 能力位");
                    break;
                case "text":
                    if (string.IsNullOrWhiteSpace(p.Text))
                        errors.Add($"{at}.text: text 原语需要提供 text");
                    break;
            }
        }
    }

    /// <summary>功能区标准单元格布局声明校验：占格数在合法范围，九宫格锚点为规范取值。</summary>
    private static void ValidateLayout(string at, int? spanCols, int? spanRows, string? cellAnchor, List<string> errors)
    {
        if (spanCols.HasValue && (spanCols.Value < 1 || spanCols.Value > WidgetLimits.MaxColumns))
            errors.Add($"{at}.spanCols: {spanCols.Value} 超出 [1, {WidgetLimits.MaxColumns}]");
        if (spanRows.HasValue && (spanRows.Value < 1 || spanRows.Value > WidgetLimits.MaxRows))
            errors.Add($"{at}.spanRows: {spanRows.Value} 超出 [1, {WidgetLimits.MaxRows}]");
        if (!string.IsNullOrWhiteSpace(cellAnchor) && !WidgetLayoutSpec.IsAllowedCellAnchor(cellAnchor))
            errors.Add($"{at}.cellAnchor: 未知锚点 '{cellAnchor}'（允许：{string.Join("/", WidgetLayoutSpec.AllowedCellAnchors)}）");
    }

    private static void ValidateSettings(WidgetPackageManifest m, List<string> errors)
    {
        var s = m.Settings!;
        if (s.Fields == null) return;
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < s.Fields.Count; i++)
        {
            var f = s.Fields[i];
            string at = $"settings.fields[{i}]";
            if (f == null || string.IsNullOrWhiteSpace(f.Key)) { errors.Add($"{at}.key: 必填"); continue; }
            if (!keys.Add(f.Key)) errors.Add($"{at}.key: 重复键 '{f.Key}'");
            string type = (f.Type ?? "").Trim();
            if (Array.IndexOf(SettingTypes, type) < 0)
                errors.Add($"{at}.type: 未知类型 '{f.Type}'（允许：{string.Join("/", SettingTypes)}）");
            if (string.IsNullOrWhiteSpace(f.Label)) errors.Add($"{at}.label: 必填");
            if (type == "folder" && (m.Capabilities & WidgetCapability.File) == 0)
                errors.Add($"{at}: folder 类型设置项需要声明 File 能力位");
            if (type == "perfItems")
            {
                if ((m.Capabilities & WidgetCapability.Performance) == 0)
                    errors.Add($"{at}: perfItems 类型设置项需要声明 Performance 能力位");
                if (string.IsNullOrWhiteSpace(f.OrderField))
                    errors.Add($"{at}.orderField: perfItems 必须声明排序存储键");
                if (string.IsNullOrWhiteSpace(f.EnabledField))
                    errors.Add($"{at}.enabledField: perfItems 必须声明显隐存储键");
            }
            if (type == "select" && (f.Options == null || f.Options.Count == 0))
                errors.Add($"{at}.options: select 必须提供 options");
            if (type == "multiSelect")
            {
                string src = (f.OptionsSource ?? "").Trim();
                if (src.Length == 0 && (f.Options == null || f.Options.Count == 0))
                    errors.Add($"{at}: multiSelect 需要 options 或 optionsSource");
                if (src.Length > 0 && src != "media.apps")
                    errors.Add($"{at}.optionsSource: 未知选项源 '{f.OptionsSource}'（v1 支持：media.apps）");
                if (src == "media.apps" && (m.Capabilities & WidgetCapability.Media) == 0)
                    errors.Add($"{at}: media.apps 需要声明 Media 能力位");
            }
        }
    }

    /// <summary>
    /// 规范 v2.1：校验 dialogs[] 的格/元素双层声明。
    /// 格坐标只表达占用与合并，元素必须落在功能格内（越出功能格报错）；控件类型与绑定源白名单校验。
    /// </summary>
    public static void ValidateDialogs(WidgetPackageManifest m, List<string> errors)
    {
        var dialogs = m.Dialogs!;
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int di = 0; di < dialogs.Count; di++)
        {
            var d = dialogs[di];
            string at = $"dialogs[{di}]";
            if (d == null) { errors.Add($"{at}: 不能为空"); continue; }
            if (string.IsNullOrWhiteSpace(d.Id)) errors.Add($"{at}.id: 必填");
            else if (!IdPattern.IsMatch(d.Id)) errors.Add($"{at}.id: '{d.Id}' 只允许字母/数字/点/下划线/连字符");
            else if (!ids.Add(d.Id)) errors.Add($"{at}.id: 重复 id '{d.Id}'");
            if (d.Columns < 1 || d.Columns > WidgetLimits.MaxColumns)
                errors.Add($"{at}.columns: {d.Columns} 超出 [1, {WidgetLimits.MaxColumns}]");
            if (d.Rows < 1 || d.Rows > WidgetLimits.MaxRows)
                errors.Add($"{at}.rows: {d.Rows} 超出 [1, {WidgetLimits.MaxRows}]");
            if (d.Elements == null || d.Elements.Count == 0)
            { errors.Add($"{at}.elements: 至少声明一个元素"); continue; }

            // 一格式可含多元素（或零元素），只校验不越出功能格，不做格占用互斥。
            for (int ei = 0; ei < d.Elements.Count; ei++)
            {
                var e = d.Elements[ei];
                string eat = $"{at}.elements[{ei}]";
                if (e == null) { errors.Add($"{eat}: 不能为空"); continue; }
                string type = (e.Type ?? "").Trim().ToLowerInvariant();
                if (Array.IndexOf(DialogElementTypes, type) < 0)
                    errors.Add($"{eat}.type: 未知控件 '{e.Type}'（允许：{string.Join("/", DialogElementTypes)}）");
                if (e.Col < 0 || e.Row < 0) errors.Add($"{eat}: col/row 不能为负");
                if (e.SpanCols < 1 || e.SpanCols > WidgetLimits.MaxColumns)
                    errors.Add($"{eat}.spanCols: {e.SpanCols} 超出 [1, {WidgetLimits.MaxColumns}]");
                if (e.SpanRows < 1 || e.SpanRows > WidgetLimits.MaxRows)
                    errors.Add($"{eat}.spanRows: {e.SpanRows} 超出 [1, {WidgetLimits.MaxRows}]");
                if (e.Col + e.SpanCols > d.Columns || e.Row + e.SpanRows > d.Rows)
                    errors.Add($"{eat}: 越出功能格（col+spanCols<=columns、row+spanRows<=rows）");
                string bind = (e.Bind ?? "").Trim();
                if (bind.Length > 0 && Array.IndexOf(DialogBinds, bind) < 0)
                    errors.Add($"{eat}.bind: 未知绑定源 '{e.Bind}'（允许：{string.Join("/", DialogBinds)}）");
                if (type == "list" && bind.Length == 0)
                    errors.Add($"{eat}.bind: list 控件必须声明数据源绑定");
                if (type == "button" && string.IsNullOrWhiteSpace(e.Action))
                    errors.Add($"{eat}.action: button 控件必须声明命令");
                if ((type == "toggle" || type == "input") && bind.Length == 0
                    && string.IsNullOrWhiteSpace(e.Key))
                    errors.Add($"{eat}: {type} 控件需要 key 或 bind");
                if (!string.IsNullOrWhiteSpace(e.Icon) && !WidgetLayoutSpec.IsAllowedIcon(e.Icon))
                    errors.Add($"{eat}.icon: 未知图标别名 '{e.Icon}'");
            }
        }
    }

    private static void ValidateZones(WidgetPackageManifest m, List<string> errors)
    {
        foreach (var kv in m.Zones!)
        {
            string key = kv.Key;
            if (Array.IndexOf(ZoneKeys, key) < 0)
            {
                errors.Add($"zones.{key}: 未知开放区（允许：top/bottomRight/left/right，对应 2/5/8/9 区）");
                continue;
            }
            var z = kv.Value;
            if (z == null) { errors.Add($"zones.{key}: 不能为空"); continue; }
            if (z.Buttons != null && z.Buttons.Count > 0)
            {
                // 按钮组仅允许用于上外延区（区 2），按顺序水平居中固定在顶部中央
                if (key != "top")
                    errors.Add($"zones.{key}.buttons: 按钮组仅支持 top 区");
                if (z.Buttons.Count > 5)
                    errors.Add($"zones.{key}.buttons: 最多 5 个按钮");
                for (int bi = 0; bi < z.Buttons.Count; bi++)
                {
                    var b = z.Buttons[bi];
                    string bat = $"zones.{key}.buttons[{bi}]";
                    if (b == null) { errors.Add($"{bat}: 不能为空"); continue; }
                    if (string.IsNullOrWhiteSpace(b.Icon) || !WidgetLayoutSpec.IsAllowedIcon(b.Icon))
                        errors.Add($"{bat}.icon: 未知图标别名 '{b.Icon}'");
                    if (string.IsNullOrWhiteSpace(b.CommandId))
                        errors.Add($"{bat}.commandId: 必填");
                    else ValidateCommandId($"{bat}.commandId", b.CommandId, errors);
                }
                continue;
            }
            if (string.IsNullOrWhiteSpace(z.Icon) || !WidgetLayoutSpec.IsAllowedIcon(z.Icon))
                errors.Add($"zones.{key}.icon: 未知图标别名 '{z.Icon}'");
            if (string.IsNullOrWhiteSpace(z.CommandId))
                errors.Add($"zones.{key}.commandId: 必填");
            else ValidateCommandId($"zones.{key}.commandId", z.CommandId, errors);
        }
    }

    /// <summary>
    /// 命令命名空间的形式校验（零门控）：只校验舞台级通用动作 shell.open: 的 target 形式，
    /// 不做能力位检查；其余命令留给宿主/插件 provider 在运行时按契约处理。
    /// </summary>
    public const string ShellOpenPrefix = "shell.open:";

    public static bool IsAllowedShellOpenTarget(string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return false;
        string t = target.Trim();
        if (t.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return true;
        if (t.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase)) return true;
        if (t.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("explorer.exe ", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static void ValidateCommandId(string at, string? command, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(command)) return;
        string cmd = command.Trim();
        if (!cmd.StartsWith(ShellOpenPrefix, StringComparison.OrdinalIgnoreCase)) return;
        string target = cmd.Substring(ShellOpenPrefix.Length).Trim();
        if (!IsAllowedShellOpenTarget(target))
            errors.Add($"{at}: shell.open: 目标形式不合法 '{target}'（允许 https?://、ms-settings:、explorer.exe）");
    }

    /// <summary>provider 声明的形式校验（只增不改、零门控）：不做审核/能力位检查，仅校验 kind 与文件存在性形式。</summary>
    private static void ValidateProvider(WidgetProviderSpec? p, List<string> errors)
    {
        if (p == null) return;
        string kind = (p.Kind ?? "").Trim().ToLowerInvariant();
        if (kind.Length == 0) return;
        if (kind != "declarative" && kind != "native" && kind != "script")
        {
            errors.Add($"provider.kind: 未知实现形态 '{p.Kind}'（允许 declarative / native / script）");
            return;
        }
        string file = (p.File ?? "").Trim();
        if (kind != "declarative" && file.Length == 0)
            errors.Add($"provider.file: {kind} provider 必须声明包内实现文件路径");
        if (file.Length > 0 && (file.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(file)))
            errors.Add($"provider.file: 必须是包内相对路径 '{file}'");
    }

    /// <summary>从路径（manifest.json / 插件目录 / .zip 包）加载并校验，返回错误列表。</summary>
    public static List<string> LintPath(string path, out string subject)
    {
        subject = path;
        var errors = new List<string>();
        try
        {
            if (Directory.Exists(path))
            {
                string manifestPath = Path.Combine(path, "manifest.json");
                if (!File.Exists(manifestPath))
                {
                    errors.Add("目录缺少 manifest.json");
                    return errors;
                }
                return LintJson(File.ReadAllText(manifestPath));
            }
            if (!File.Exists(path))
            {
                errors.Add("文件不存在");
                return errors;
            }
            if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                var contents = WidgetPackageReader.Read(path);
                if (string.IsNullOrWhiteSpace(contents.Manifest.Id)) contents.Manifest.Id = Path.GetFileNameWithoutExtension(path);
                return Validate(contents.Manifest);
            }
            return LintJson(File.ReadAllText(path));
        }
        catch (Exception ex)
        {
            errors.Add($"读取失败: {ex.Message}");
            return errors;
        }
    }

    public static List<string> LintJson(string json)
    {
        try
        {
            var manifest = JsonSerializer.Deserialize(json, PackageJsonContext.Default.WidgetPackageManifest);
            if (manifest == null) return new List<string> { "manifest.json 无法解析" };
            return Validate(manifest);
        }
        catch (Exception ex)
        {
            return new List<string> { "manifest.json 解析失败: " + ex.Message };
        }
    }
}
