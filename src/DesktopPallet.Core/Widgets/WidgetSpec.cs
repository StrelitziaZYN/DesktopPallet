using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DesktopPallet.Core.Widgets;

/// <summary>
/// 官方插件规范 v1 —— 声明式 UI（manifest.ui）。
/// 宿主按原语把 manifest 声明直接编译为 display-list 帧，插件无需脚本即可运行；
/// 需要动态逻辑的复杂插件仍可保留入口脚本（脚本扩展）。
/// </summary>
public sealed class WidgetUiSpec
{
    /// <summary>默认标题；为空时取 manifest.name。</summary>
    public string Title { get; set; } = "";
    /// <summary>标题图标别名（规范图标集，见 WidgetLayoutSpec.AllowedIcons）。</summary>
    public string Icon { get; set; } = "";
    /// <summary>无内容时的占位文案。</summary>
    public string EmptyText { get; set; } = "";
    /// <summary>内容原语列表，按顺序铺入功能区网格（每项占一格）。</summary>
    public List<WidgetPrimitiveDef> Primitives { get; set; } = new();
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
}

/// <summary>宿主统一渲染的设置表单 schema（manifest.settings）。</summary>
public sealed class WidgetSettingsSchema
{
    public List<WidgetSettingField> Fields { get; set; } = new();
}

/// <summary>设置项定义。</summary>
public sealed class WidgetSettingField
{
    /// <summary>实例存储键名（同一 manifest 内唯一）。</summary>
    public string Key { get; set; } = "";
    /// <summary>toggle | select | multiSelect | number | text。</summary>
    public string Type { get; set; } = "toggle";
    public string Label { get; set; } = "";
    public string Help { get; set; } = "";
    /// <summary>默认值（按类型解释：bool 为 "true"/"false"；select 为选项值；text 为文本）。</summary>
    public string Default { get; set; } = "";
    /// <summary>select 静态选项。</summary>
    public List<string> Options { get; set; } = new();
    /// <summary>动态选项源：v1 支持 media.apps（当前有媒体会话的应用）。</summary>
    public string OptionsSource { get; set; } = "";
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
    private static readonly string[] SettingTypes = { "toggle", "select", "multiSelect", "number", "text" };
    private static readonly string[] ZoneKeys = { "top", "bottomRight", "left" };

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
        foreach (WidgetCapability c in Enum.GetValues(typeof(WidgetCapability)))
            knownBits |= (int)c;
        if (((int)m.Capabilities & ~knownBits) != 0)
            errors.Add($"capabilities: 含未定义能力位 0x{(int)m.Capabilities & ~knownBits:X}");

        bool hasUi = m.Ui != null;
        if (!hasUi)
        {
            if (string.IsNullOrWhiteSpace(m.Entry) || !m.Entry.EndsWith(".js", StringComparison.OrdinalIgnoreCase))
                errors.Add("entry: 无 ui 声明时必须提供 .js 入口脚本");
        }
        else
        {
            ValidateUi(m, errors);
        }

        if (m.Settings != null) ValidateSettings(m, errors);
        if (m.Zones != null && m.Zones.Count > 0) ValidateZones(m, errors);
        return errors;
    }

    private static void ValidateUi(WidgetPackageManifest m, List<string> errors)
    {
        var ui = m.Ui!;
        if (!string.IsNullOrWhiteSpace(ui.Icon) && !WidgetLayoutSpec.IsAllowedIcon(ui.Icon))
            errors.Add($"ui.icon: 未知图标别名 '{ui.Icon}'");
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
            ValidateLayout(at, p.SpanCols, p.SpanRows, p.CellAnchor, errors);
            if (p.Items != null)
            {
                for (int j = 0; j < p.Items.Count; j++)
                {
                    var it = p.Items[j];
                    if (it == null) continue;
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

    private static void ValidateZones(WidgetPackageManifest m, List<string> errors)
    {
        foreach (var kv in m.Zones!)
        {
            string key = kv.Key;
            if (Array.IndexOf(ZoneKeys, key) < 0)
            {
                errors.Add($"zones.{key}: 未知开放区（允许：top/bottomRight/left，对应 2/5/8 区）");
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
                }
                continue;
            }
            if (string.IsNullOrWhiteSpace(z.Icon) || !WidgetLayoutSpec.IsAllowedIcon(z.Icon))
                errors.Add($"zones.{key}.icon: 未知图标别名 '{z.Icon}'");
            if (string.IsNullOrWhiteSpace(z.CommandId))
                errors.Add($"zones.{key}.commandId: 必填");
        }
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
