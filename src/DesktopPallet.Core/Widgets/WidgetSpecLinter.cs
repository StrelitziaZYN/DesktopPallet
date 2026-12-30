using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DesktopPallet.Core.Widgets;

/// <summary>
/// 插件规范校验器（--lint 与加载期共用）。只做静态规则校验，不做签名/信任检查。
/// </summary>
public static class WidgetSpecLinter
{
    private static readonly Regex IdPattern = new(@"^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.Compiled);
    private static readonly Regex OptionSourcePattern = new(@"^[A-Za-z][A-Za-z0-9]*(\.[A-Za-z0-9]+)*$", RegexOptions.Compiled);
    private static readonly Regex VersionPattern = new(@"^\d+\.\d+(\.\d+)?([-+][0-9A-Za-z.-]+)?$", RegexOptions.Compiled);
    private static readonly string[] PrimitiveTypes = { "items", "media", "media-control", "button", "value", "progress", "text" };
    // sourced / sourcedItems 为中性别名（方案 A §4 项 5：引擎去业务命名）；perf 旧值保留兼容。
    private static readonly string[] ItemSources = { "fs", "sourced", "perf", "media", "static" };
    private static readonly string[] SettingTypes = { "toggle", "select", "multiSelect", "number", "text", "folder", "sourcedItems", "perfItems" };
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
        // 规范：titleCommand 为通用命令 id（框架中立，不再限定 openFolder 单一枚举），
        // 由插件 provider 在 invoke 中自行处理；shell.open: 前缀目标仍按通用安全规则校验。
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
                    if (src == "fs" && !string.IsNullOrWhiteSpace(p.Action)
                        && !string.Equals(p.Action, "open", StringComparison.OrdinalIgnoreCase))
                        errors.Add($"{at}.action: v1 仅支持 open");
                    if ((!string.IsNullOrWhiteSpace(p.OrderField) || !string.IsNullOrWhiteSpace(p.EnabledField))
                        && src != "sourced" && src != "perf")
                        errors.Add($"{at}: orderField / enabledField 仅 items.source=sourced 支持");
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
            if (type == "sourcedItems" || type == "perfItems")
            {
                if (string.IsNullOrWhiteSpace(f.OrderField))
                    errors.Add($"{at}.orderField: sourcedItems 必须声明排序存储键");
                if (string.IsNullOrWhiteSpace(f.EnabledField))
                    errors.Add($"{at}.enabledField: sourcedItems 必须声明显隐存储键");
            }
            if (type == "select" && (f.Options == null || f.Options.Count == 0))
                errors.Add($"{at}.options: select 必须提供 options");
            if (type == "multiSelect")
            {
                string src = (f.OptionsSource ?? "").Trim();
                if (src.Length == 0 && (f.Options == null || f.Options.Count == 0))
                    errors.Add($"{at}: multiSelect 需要 options 或 optionsSource");
                // 选项源由插件 provider 通过 GetSourceOptions 提供（框架中立，只增不改）：
                // 引擎不再硬编码业务源名，此处仅校验形式（点分标识符）；未知源在运行时由插件返回空列表。
                if (src.Length > 0 && !OptionSourcePattern.IsMatch(src))
                    errors.Add($"{at}.optionsSource: 选项源名不合法 '{f.OptionsSource}'（应为形如 media.apps 的点分标识符）");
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
        // 舞台通用语义：打开已存在的本地文件夹或文件（如文件夹托盘的“打开文件夹”、便签编辑 .md）。
        try { if (Path.IsPathFullyQualified(t) && (Directory.Exists(t) || File.Exists(t))) return true; }
        catch { }
        return false;
    }

    private static void ValidateCommandId(string at, string? command, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(command)) return;
        string cmd = command.Trim();
        if (!cmd.StartsWith(ShellOpenPrefix, StringComparison.OrdinalIgnoreCase)) return;
        string target = cmd.Substring(ShellOpenPrefix.Length).Trim();
        if (!IsAllowedShellOpenTarget(target))
            errors.Add($"{at}: shell.open: 目标形式不合法 '{target}'（允许 https?://、ms-settings:、explorer.exe、已存在的本地绝对路径）");
    }

    /// <summary>provider 声明的形式校验（只增不改、零门控）：不做审核/能力位检查，仅校验 kind 与文件存在性形式。</summary>
    private static void ValidateProvider(WidgetProviderSpec? p, List<string> errors)
    {
        if (p == null) return;
        string kind = (p.Kind ?? "").Trim().ToLowerInvariant();
        if (kind.Length == 0) return;
        if (kind != "declarative" && kind != "native" && kind != "module" && kind != "script")
        {
            errors.Add($"provider.kind: 未知实现形态 '{p.Kind}'（允许 declarative / native / module / script）");
            return;
        }
        string file = (p.File ?? "").Trim();
        if (kind != "declarative" && file.Length == 0)
            errors.Add($"provider.file: {kind} provider 必须声明包内实现文件路径");
        if (file.Length > 0 && (file.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(file)))
            errors.Add($"provider.file: 必须是包内相对路径 '{file}'");
        // minRuntimeVersion（方案 A，可选）：仅形式校验（三段式版本号），版本是否满足由 provider-host 运行时在启动时判定。
        string minRuntime = (p.MinRuntimeVersion ?? "").Trim();
        if (minRuntime.Length > 0 && !IsThreePartVersion(minRuntime))
            errors.Add($"provider.minRuntimeVersion: 须为形如 1.0.0 的三段式版本号 '{p.MinRuntimeVersion}'");
    }

    private static bool IsThreePartVersion(string s)
    {
        var parts = s.Split('.');
        if (parts.Length != 3) return false;
        foreach (var part in parts)
        {
            if (part.Length == 0) return false;
            for (int i = 0; i < part.Length; i++)
                if (!char.IsAsciiDigit(part[i])) return false;
        }
        return true;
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
