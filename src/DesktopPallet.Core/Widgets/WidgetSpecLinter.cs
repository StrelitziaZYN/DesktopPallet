using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DesktopPallet.Core.Widgets;

/// <summary>
/// 插件规范校验器（--lint、加载期与 dp CLI 共用）。只做静态规则校验，不做签名/信任检查。
/// 规则以错误码（LintIssue.Code，见 LintIssueCatalog）产出；Validate/LintPath/LintJson 保留字符串包装以兼容旧调用方。
/// </summary>
public static class WidgetSpecLinter
{
    private static readonly Regex IdPattern = new(@"^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.Compiled);
    private static readonly Regex OptionSourcePattern = new(WidgetSpecVocabulary.OptionSourcePattern, RegexOptions.Compiled);
    private static readonly Regex VersionPattern = new(@"^\d+\.\d+(\.\d+)?([-+][0-9A-Za-z.-]+)?$", RegexOptions.Compiled);
    private static readonly string[] SettingTypes = WidgetSpecVocabulary.SettingTypes;
    private static readonly string[] DialogElementTypes = WidgetSpecVocabulary.DialogElementTypes;
    private static readonly string[] DialogBinds = WidgetSpecVocabulary.DialogBinds;
    private static readonly string[] ProviderKinds = WidgetSpecVocabulary.ProviderKinds;

    private static void Add(List<LintIssue> issues, string code, string path, string message)
        => issues.Add(new LintIssue { Code = code, Path = path, Message = message, Hint = LintIssueCatalog.HintOf(code) });

    /// <summary>校验一个解析后的 manifest，返回结构化问题列表（空 = 通过）。</summary>
    public static List<LintIssue> ValidateIssues(WidgetPackageManifest? m)
    {
        var issues = new List<LintIssue>();
        if (m == null) { Add(issues, "DP100", "", "manifest is null"); return issues; }

        if (string.IsNullOrWhiteSpace(m.Id)) Add(issues, "DP101", "id", "必填且非空");
        else if (!IdPattern.IsMatch(m.Id)) Add(issues, "DP102", "id", $"'{m.Id}' 只允许字母/数字/点/下划线/连字符，且以字母或数字开头");
        if (string.IsNullOrWhiteSpace(m.Name)) Add(issues, "DP103", "name", "必填且非空");
        if (string.IsNullOrWhiteSpace(m.Version)) Add(issues, "DP104", "version", "必填");
        else if (!VersionPattern.IsMatch(m.Version)) Add(issues, "DP105", "version", $"'{m.Version}' 不符合 x.y.z 形式");
        if (m.MinCoreAbi < 1 || m.MinCoreAbi > WidgetAbi.Version)
            Add(issues, "DP106", "minCoreAbi", $"{m.MinCoreAbi} 超出 [1, {WidgetAbi.Version}]");
        if (m.Columns < 1 || m.Columns > 12) Add(issues, "DP107", "columns", $"{m.Columns} 超出 [1, 12]");
        if (m.Rows < 1 || m.Rows > 16) Add(issues, "DP108", "rows", $"{m.Rows} 超出 [1, 16]");
        if (m.IntervalMs < 0) Add(issues, "DP109", "intervalMs", "不能为负");
        if (m.Ui == null)
            Add(issues, "DP111", "ui", "manifest 必须声明 ui（静态基础帧）");
        else
            ValidateUi(m.Ui, issues);

        if (m.Settings != null) ValidateSettings(m, issues);
        if (m.Dialogs != null && m.Dialogs.Count > 0) ValidateDialogs(m, issues);
        ValidateProvider(m.Provider, issues);
        if (!string.IsNullOrWhiteSpace(m.ShowDialogSpec))
        {
            bool found = false;
            if (m.Dialogs != null)
                foreach (var d in m.Dialogs)
                    if (d != null && string.Equals(d.Id, m.ShowDialogSpec.Trim(), StringComparison.OrdinalIgnoreCase))
                    { found = true; break; }
            if (!found) Add(issues, "DP112", "showDialogSpec", $"未声明 id 为 '{m.ShowDialogSpec}' 的对话框");
        }
        return issues;
    }

    /// <summary>
    /// 静态基础帧（manifest.ui，与 WidgetFrame 同型）的节点校验：图标、命令、条目/元素布局，
    /// 以及静态槽位（slots）与顶中按钮组（topButtons）。不再有原语词汇。
    /// </summary>
    private static void ValidateUi(WidgetFrame ui, List<LintIssue> issues)
    {
        if (!string.IsNullOrWhiteSpace(ui.Icon) && !WidgetLayoutSpec.IsAllowedIcon(ui.Icon))
            Add(issues, "DP201", "ui.icon", $"未知图标别名 '{ui.Icon}'");
        // titleCommandId 为通用命令 id（框架中立），由插件 provider 在 invoke 中自行处理；
        // shell.open: 前缀目标仍按通用安全规则校验。
        ValidateCommandId("ui.titleCommandId", ui.TitleCommandId, issues, "DP202");

        if (ui.Items != null)
        {
            for (int i = 0; i < ui.Items.Count; i++)
            {
                var it = ui.Items[i];
                string at = $"ui.items[{i}]";
                if (it == null) { Add(issues, "DP203", at, "不能为空"); continue; }
                if (!string.IsNullOrWhiteSpace(it.Icon) && !WidgetLayoutSpec.IsAllowedIcon(it.Icon))
                    Add(issues, "DP204", $"{at}.icon", $"未知图标别名 '{it.Icon}'");
                ValidateCommandId($"{at}.commandId", it.CommandId, issues, "DP205");
                ValidateLayout(at, it.SpanCols, it.SpanRows, it.CellAnchor, issues);
                if (it.Elements == null) continue;
                for (int j = 0; j < it.Elements.Count; j++)
                {
                    var el = it.Elements[j];
                    string eat = $"{at}.elements[{j}]";
                    if (el == null) { Add(issues, "DP209", eat, "不能为空"); continue; }
                    if (!string.IsNullOrWhiteSpace(el.Icon) && !WidgetLayoutSpec.IsAllowedIcon(el.Icon))
                        Add(issues, "DP210", $"{eat}.icon", $"未知图标别名 '{el.Icon}'");
                    if (!string.IsNullOrWhiteSpace(el.CellAnchor) && !WidgetLayoutSpec.IsAllowedCellAnchor(el.CellAnchor))
                        Add(issues, "DP211", $"{eat}.cellAnchor", $"未知锚点 '{el.CellAnchor}'（允许：{string.Join("/", WidgetLayoutSpec.AllowedCellAnchors)}）");
                    string units = (el.Units ?? "").Trim().ToLowerInvariant();
                    if (units.Length > 0 && units != "cell" && units != "px")
                        Add(issues, "DP212", $"{eat}.units", "仅支持 cell / px");
                    ValidateCommandId($"{eat}.commandId", el.CommandId, issues, "DP213");
                }
            }
        }

        if (ui.Slots != null)
        {
            for (int i = 0; i < ui.Slots.Count; i++)
            {
                var sl = ui.Slots[i];
                string at = $"ui.slots[{i}]";
                if (sl == null) { Add(issues, "DP214", at, "不能为空"); continue; }
                if (!WidgetLayoutSpec.IsDeclarableSlot(sl.Slot))
                    Add(issues, "DP215", $"{at}.slot", $"未知槽位 '{sl.Slot}'（允许：{string.Join("/", WidgetLayoutSpec.DeclarableSlots)}）");
                if (string.IsNullOrWhiteSpace(sl.Icon) || !WidgetLayoutSpec.IsAllowedIcon(sl.Icon))
                    Add(issues, "DP216", $"{at}.icon", $"未知图标别名 '{sl.Icon}'");
                if (string.IsNullOrWhiteSpace(sl.CommandId))
                    Add(issues, "DP217", $"{at}.commandId", "必填");
                else ValidateCommandId($"{at}.commandId", sl.CommandId, issues, "DP218");
            }
        }

        if (ui.TopButtons != null)
        {
            if (ui.TopButtons.Count > 5)
                Add(issues, "DP219", "ui.topButtons", "最多 5 个按钮");
            for (int i = 0; i < ui.TopButtons.Count; i++)
            {
                var b = ui.TopButtons[i];
                string at = $"ui.topButtons[{i}]";
                if (b == null) { Add(issues, "DP220", at, "不能为空"); continue; }
                if (string.IsNullOrWhiteSpace(b.Icon) || !WidgetLayoutSpec.IsAllowedIcon(b.Icon))
                    Add(issues, "DP221", $"{at}.icon", $"未知图标别名 '{b.Icon}'");
                if (string.IsNullOrWhiteSpace(b.CommandId))
                    Add(issues, "DP222", $"{at}.commandId", "必填");
                else ValidateCommandId($"{at}.commandId", b.CommandId, issues, "DP223");
            }
        }
    }

    /// <summary>功能区标准单元格布局声明校验：占格数在合法范围，九宫格锚点为规范取值。</summary>
    private static void ValidateLayout(string at, int? spanCols, int? spanRows, string? cellAnchor, List<LintIssue> issues)
    {
        if (spanCols.HasValue && (spanCols.Value < 1 || spanCols.Value > WidgetLimits.MaxColumns))
            Add(issues, "DP206", $"{at}.spanCols", $"{spanCols.Value} 超出 [1, {WidgetLimits.MaxColumns}]");
        if (spanRows.HasValue && (spanRows.Value < 1 || spanRows.Value > WidgetLimits.MaxRows))
            Add(issues, "DP207", $"{at}.spanRows", $"{spanRows.Value} 超出 [1, {WidgetLimits.MaxRows}]");
        if (!string.IsNullOrWhiteSpace(cellAnchor) && !WidgetLayoutSpec.IsAllowedCellAnchor(cellAnchor))
            Add(issues, "DP208", $"{at}.cellAnchor", $"未知锚点 '{cellAnchor}'（允许：{string.Join("/", WidgetLayoutSpec.AllowedCellAnchors)}）");
    }

    private static void ValidateSettings(WidgetPackageManifest m, List<LintIssue> issues)
    {
        var s = m.Settings!;
        if (s.Fields == null) return;
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < s.Fields.Count; i++)
        {
            var f = s.Fields[i];
            string at = $"settings.fields[{i}]";
            if (f == null || string.IsNullOrWhiteSpace(f.Key)) { Add(issues, "DP301", $"{at}.key", "必填"); continue; }
            if (!keys.Add(f.Key)) Add(issues, "DP302", $"{at}.key", $"重复键 '{f.Key}'");
            string type = (f.Type ?? "").Trim();
            if (Array.IndexOf(SettingTypes, type) < 0)
                Add(issues, "DP303", $"{at}.type", $"未知类型 '{f.Type}'（允许：{string.Join("/", SettingTypes)}）");
            if (string.IsNullOrWhiteSpace(f.Label)) Add(issues, "DP304", $"{at}.label", "必填");
            if (type == "sourcedItems" || type == "perfItems")
            {
                if (string.IsNullOrWhiteSpace(f.OrderField))
                    Add(issues, "DP305", $"{at}.orderField", "sourcedItems 必须声明排序存储键");
                if (string.IsNullOrWhiteSpace(f.EnabledField))
                    Add(issues, "DP306", $"{at}.enabledField", "sourcedItems 必须声明显隐存储键");
            }
            if (type == "select" && (f.Options == null || f.Options.Count == 0))
                Add(issues, "DP307", $"{at}.options", "select 必须提供 options");
            if (type == "multiSelect")
            {
                string src = (f.OptionsSource ?? "").Trim();
                if (src.Length == 0 && (f.Options == null || f.Options.Count == 0))
                    Add(issues, "DP308", at, "multiSelect 需要 options 或 optionsSource");
                // 选项源由插件 provider 通过 GetSourceOptions 提供（框架中立，只增不改）：
                // 引擎不再硬编码业务源名，此处仅校验形式（点分标识符）；未知源在运行时由插件返回空列表。
                if (src.Length > 0 && !OptionSourcePattern.IsMatch(src))
                    Add(issues, "DP309", $"{at}.optionsSource", $"选项源名不合法 '{f.OptionsSource}'（应为形如 media.apps 的点分标识符）");
            }
        }
    }

    /// <summary>
    /// 规范 v2.1：校验 dialogs[] 的格/元素双层声明。
    /// 格坐标只表达占用与合并，元素必须落在功能格内（越出功能格报错）；控件类型与绑定源白名单校验。
    /// </summary>
    public static void ValidateDialogs(WidgetPackageManifest m, List<LintIssue> issues)
    {
        var dialogs = m.Dialogs!;
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int di = 0; di < dialogs.Count; di++)
        {
            var d = dialogs[di];
            string at = $"dialogs[{di}]";
            if (d == null) { Add(issues, "DP401", at, "不能为空"); continue; }
            if (string.IsNullOrWhiteSpace(d.Id)) Add(issues, "DP402", $"{at}.id", "必填");
            else if (!IdPattern.IsMatch(d.Id)) Add(issues, "DP403", $"{at}.id", $"'{d.Id}' 只允许字母/数字/点/下划线/连字符");
            else if (!ids.Add(d.Id)) Add(issues, "DP404", $"{at}.id", $"重复 id '{d.Id}'");
            if (d.Columns < 1 || d.Columns > WidgetLimits.MaxColumns)
                Add(issues, "DP405", $"{at}.columns", $"{d.Columns} 超出 [1, {WidgetLimits.MaxColumns}]");
            if (d.Rows < 1 || d.Rows > WidgetLimits.MaxRows)
                Add(issues, "DP406", $"{at}.rows", $"{d.Rows} 超出 [1, {WidgetLimits.MaxRows}]");
            if (d.Elements == null || d.Elements.Count == 0)
            { Add(issues, "DP407", $"{at}.elements", "至少声明一个元素"); continue; }

            // 一格式可含多元素（或零元素），只校验不越出功能格，不做格占用互斥。
            for (int ei = 0; ei < d.Elements.Count; ei++)
            {
                var e = d.Elements[ei];
                string eat = $"{at}.elements[{ei}]";
                if (e == null) { Add(issues, "DP408", eat, "不能为空"); continue; }
                string type = (e.Type ?? "").Trim().ToLowerInvariant();
                if (Array.IndexOf(DialogElementTypes, type) < 0)
                    Add(issues, "DP409", $"{eat}.type", $"未知控件 '{e.Type}'（允许：{string.Join("/", DialogElementTypes)}）");
                if (e.Col < 0 || e.Row < 0) Add(issues, "DP410", eat, "col/row 不能为负");
                if (e.SpanCols < 1 || e.SpanCols > WidgetLimits.MaxColumns)
                    Add(issues, "DP411", $"{eat}.spanCols", $"{e.SpanCols} 超出 [1, {WidgetLimits.MaxColumns}]");
                if (e.SpanRows < 1 || e.SpanRows > WidgetLimits.MaxRows)
                    Add(issues, "DP412", $"{eat}.spanRows", $"{e.SpanRows} 超出 [1, {WidgetLimits.MaxRows}]");
                if (e.Col + e.SpanCols > d.Columns || e.Row + e.SpanRows > d.Rows)
                    Add(issues, "DP413", eat, "越出功能格（col+spanCols<=columns、row+spanRows<=rows）");
                string bind = (e.Bind ?? "").Trim();
                if (bind.Length > 0 && Array.IndexOf(DialogBinds, bind) < 0)
                    Add(issues, "DP414", $"{eat}.bind", $"未知绑定源 '{e.Bind}'（允许：{string.Join("/", DialogBinds)}）");
                if (type == "list" && bind.Length == 0)
                    Add(issues, "DP415", $"{eat}.bind", "list 控件必须声明数据源绑定");
                if (type == "button" && string.IsNullOrWhiteSpace(e.Action))
                    Add(issues, "DP416", $"{eat}.action", "button 控件必须声明命令");
                if ((type == "toggle" || type == "input") && bind.Length == 0
                    && string.IsNullOrWhiteSpace(e.Key))
                    Add(issues, "DP417", eat, $"{type} 控件需要 key 或 bind");
                if (!string.IsNullOrWhiteSpace(e.Icon) && !WidgetLayoutSpec.IsAllowedIcon(e.Icon))
                    Add(issues, "DP418", $"{eat}.icon", $"未知图标别名 '{e.Icon}'");
            }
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

    private static void ValidateCommandId(string at, string? command, List<LintIssue> issues, string code)
    {
        if (string.IsNullOrWhiteSpace(command)) return;
        string cmd = command.Trim();
        if (!cmd.StartsWith(ShellOpenPrefix, StringComparison.OrdinalIgnoreCase)) return;
        string target = cmd.Substring(ShellOpenPrefix.Length).Trim();
        if (!IsAllowedShellOpenTarget(target))
            Add(issues, code, at, $"shell.open: 目标形式不合法 '{target}'（允许 https?://、ms-settings:、explorer.exe、已存在的本地绝对路径）");
    }

    /// <summary>provider 声明的形式校验（只增不改、零门控）：不做审核/能力位检查，仅校验 kind 与文件存在性形式。</summary>
    private static void ValidateProvider(WidgetProviderSpec? p, List<LintIssue> issues)
    {
        if (p == null) return;
        string kind = (p.Kind ?? "").Trim().ToLowerInvariant();
        if (kind.Length == 0) return;
        if (Array.IndexOf(ProviderKinds, kind) < 0)
        {
            Add(issues, "DP601", "provider.kind", $"未知实现形态 '{p.Kind}'（允许：{string.Join(" / ", ProviderKinds)}）");
            return;
        }
        string file = (p.File ?? "").Trim();
        if (kind != "declarative" && file.Length == 0)
            Add(issues, "DP602", "provider.file", $"{kind} provider 必须声明包内实现文件路径");
        if (file.Length > 0 && (file.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(file)))
            Add(issues, "DP603", "provider.file", $"必须是包内相对路径 '{file}'");
        // minRuntimeVersion（方案 A，可选）：仅形式校验（三段式版本号），版本是否满足由 provider-host 运行时在启动时判定。
        string minRuntime = (p.MinRuntimeVersion ?? "").Trim();
        if (minRuntime.Length > 0 && !IsThreePartVersion(minRuntime))
            Add(issues, "DP604", "provider.minRuntimeVersion", $"须为形如 1.0.0 的三段式版本号 '{p.MinRuntimeVersion}'");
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

    /// <summary>从路径（manifest.json / 插件目录 / .zip 包）加载并校验，返回结构化问题列表。</summary>
    public static List<LintIssue> LintPathIssues(string path, out string subject)
    {
        subject = path;
        var issues = new List<LintIssue>();
        try
        {
            if (Directory.Exists(path))
            {
                string manifestPath = Path.Combine(path, "manifest.json");
                if (!File.Exists(manifestPath))
                {
                    Add(issues, "DP701", "", "目录缺少 manifest.json");
                    return issues;
                }
                return LintJsonIssues(File.ReadAllText(manifestPath));
            }
            if (!File.Exists(path))
            {
                Add(issues, "DP702", "", "文件不存在");
                return issues;
            }
            if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                var contents = WidgetPackageReader.Read(path);
                if (string.IsNullOrWhiteSpace(contents.Manifest.Id)) contents.Manifest.Id = Path.GetFileNameWithoutExtension(path);
                return ValidateIssues(contents.Manifest);
            }
            return LintJsonIssues(File.ReadAllText(path));
        }
        catch (Exception ex)
        {
            Add(issues, "DP703", "", $"读取失败: {ex.Message}");
            return issues;
        }
    }

    public static List<LintIssue> LintJsonIssues(string json)
    {
        try
        {
            var manifest = JsonSerializer.Deserialize(json, PackageJsonContext.Default.WidgetPackageManifest);
            if (manifest == null) return new List<LintIssue> { new() { Code = "DP705", Message = "manifest.json 无法解析", Hint = LintIssueCatalog.HintOf("DP705") } };
            var issues = ValidateIssues(manifest);
            CheckLegacyFields(json, issues);
            return issues;
        }
        catch (Exception ex)
        {
            return new List<LintIssue>
            {
                new() { Code = "DP704", Message = "manifest.json 解析失败: " + ex.Message, Hint = LintIssueCatalog.HintOf("DP704") }
            };
        }
    }

    /// <summary>
    /// 规范 v3.0 破坏性清理的旧字段显式拒绝：反序列化会忽略未知字段，若静默放过，
    /// 旧清单会「lint 通过但画面为空」。因此直接扫原始 JSON，命中即报 DP113 并给出迁移提示。
    /// </summary>
    private static void CheckLegacyFields(string json, List<LintIssue> issues)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            if (issues.Exists(i => i.Code == "DP113")) return;
            foreach (var legacy in new[] { "capabilities", "entry", "isolation", "zones" })
                if (root.TryGetProperty(legacy, out _))
                    Add(issues, "DP113", legacy, $"规范 v3.0 已移除字段 '{legacy}'");
            if (root.TryGetProperty("ui", out var ui) && ui.ValueKind == JsonValueKind.Object)
            {
                foreach (var legacy in new[] { "primitives", "titleCommand", "emptyTextHidden" })
                    if (ui.TryGetProperty(legacy, out _))
                        Add(issues, "DP113", $"ui.{legacy}", $"规范 v3.0 已移除字段 'ui.{legacy}'");
            }
        }
        catch { /* 解析失败已由 DP704 报告 */ }
    }

    // ---- 字符串包装（兼容旧调用方：宿主加载期、旧 --lint） ----

    /// <summary>校验一个解析后的 manifest，返回错误文本列表（空 = 通过）。</summary>
    public static List<string> Validate(WidgetPackageManifest m)
        => ValidateIssues(m).Select(i => i.ToString()).ToList();

    /// <summary>从路径加载并校验，返回错误文本列表（空 = 通过）。</summary>
    public static List<string> LintPath(string path, out string subject)
    {
        var issues = LintPathIssues(path, out subject);
        return issues.Select(i => i.ToString()).ToList();
    }

    public static List<string> LintJson(string json)
        => LintJsonIssues(json).Select(i => i.ToString()).ToList();

    /// <summary>校验 dialogs[]（字符串包装，供旧调用方）。</summary>
    public static void ValidateDialogs(WidgetPackageManifest m, List<string> errors)
    {
        var issues = new List<LintIssue>();
        ValidateDialogs(m, issues);
        foreach (var i in issues) errors.Add(i.ToString());
    }
}
