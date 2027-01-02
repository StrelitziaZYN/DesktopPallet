using System.IO.Compression;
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
    private static readonly Regex TabPattern = new(@"^[a-z0-9][a-z0-9._-]{0,63}$", RegexOptions.Compiled);
    private static readonly Regex IconKeyPattern = new(@"^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.Compiled);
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
        if (!string.IsNullOrWhiteSpace(m.Tab) && !TabPattern.IsMatch(m.Tab.Trim()))
            Add(issues, "DP114", "tab", $"'{m.Tab}' 只允许小写字母/数字/点/下划线/连字符");
        if (m.Ui == null)
            Add(issues, "DP111", "ui", "manifest 必须声明 ui（静态基础帧）");
        else
            ValidateUi(m, issues);

        ValidateIconsMap(m, issues);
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
    private static HashSet<string> LocalIconAliases(WidgetPackageManifest m)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (m.Icons == null) return set;
        foreach (var kv in m.Icons)
            if (!string.IsNullOrWhiteSpace(kv.Key)) set.Add(kv.Key.Trim());
        return set;
    }

    private static bool IsKnownIcon(string? icon, HashSet<string> local)
    {
        if (string.IsNullOrWhiteSpace(icon)) return false;
        string key = icon.Trim();
        // 别名内容由内置图标包与 manifest.icons 声明，静态校验只保证语法（标识符）；
        // 运行期由宿主图标注册表解析，未知别名回退到 chrome.fallback。
        return WidgetIconRef.IsValid(key);
    }

    /// <summary>校验 manifest.icons 映射（R1）：键为合法别名，值为 assets/ 下的图片引用。</summary>
    private static void ValidateIconsMap(WidgetPackageManifest m, List<LintIssue> issues)
    {
        if (m.Icons == null) return;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in m.Icons)
        {
            string key = (kv.Key ?? "").Trim();
            string at = $"icons.{key}";
            if (key.Length == 0 || !IconKeyPattern.IsMatch(key))
            {
                Add(issues, "DP510", at, $"图标名 '{kv.Key}' 非法（仅允许字母/数字/点/下划线/连字符，且以字母或数字开头）");
                continue;
            }
            if (!seen.Add(key)) Add(issues, "DP510", at, $"图标名 '{key}' 重复（忽略大小写）");
            ValidateAssetReference(kv.Value, at, issues);
        }
    }

    /// <summary>
    /// 元素视觉字段校验：图片元素（R1）、变换/过渡（R2）、矢量图元与序列帧（R3）。
    /// 只校验形式与取值范围，颜色令牌与别名是否可解析由运行期决定。
    /// </summary>
    private static void ValidateElementVisual(WidgetFrameElement el, string eat, List<LintIssue> issues)
    {
        string type = (el.Type ?? "").Trim().ToLowerInvariant();
        bool typeAllowed = type.Length == 0 || type == "auto" || type == "image" || type == "rect" || type == "ellipse"
            || type == "line" || type == "polyline" || type == "arc" || type == "sprite";
        if (!typeAllowed)
        {
            Add(issues, "DP504", $"{eat}.type", $"未知元素类型 '{el.Type}'");
            return;
        }
        bool isImage = type == "image";
        bool isShape = type is "rect" or "ellipse" or "line" or "polyline" or "arc";
        bool isSprite = type == "sprite";

        bool hasAsset = !string.IsNullOrWhiteSpace(el.Asset);
        if (type == "image" && !hasAsset)
            Add(issues, "DP505", $"{eat}.asset", "image 元素必须声明 asset（assets/ 下的图片路径）");
        if (hasAsset && type.Length > 0 && type != "auto" && type != "image")
            Add(issues, "DP505", $"{eat}.asset", "asset 仅用于 image 元素");
        if (hasAsset) ValidateAssetReference(el.Asset, $"{eat}.asset", issues);
        if (!isImage && (type.Length == 0 || type == "auto") && hasAsset) isImage = true;

        if (isImage)
        {
            string fit = (el.Fit ?? "").Trim().ToLowerInvariant();
            if (fit.Length > 0 && Array.IndexOf(WidgetSpecVocabulary.ImageFits, fit) < 0)
                Add(issues, "DP506", $"{eat}.fit", $"未知 fit '{el.Fit}'（允许：空 / contain / cover / stretch）");
            string tint = (el.Tint ?? "").Trim().ToLowerInvariant();
            if (tint.Length > 0 && Array.IndexOf(WidgetSpecVocabulary.ImageTintTokens, tint) < 0)
                Add(issues, "DP507", $"{eat}.tint", $"未知 tint 令牌 '{el.Tint}'（允许：空 / text / muted / accent / error）");
            if (!double.IsFinite(el.Opacity) || el.Opacity < 0 || el.Opacity > 1)
                Add(issues, "DP508", $"{eat}.opacity", $"opacity={el.Opacity} 超出 [0, 1]");
        }

        // ---- 变换、过渡与命中（R2）----
        if (!string.IsNullOrEmpty(el.Key))
        {
            string k = el.Key.Trim();
            if (k.Length == 0 || k.Length > 64 || !WidgetIconRef.IsValid(k) || k.Contains(' '))
                Add(issues, "DP513", $"{eat}.key", $"key '{el.Key}' 非法（1..64 字符标识符）");
        }
        if (el.Hit is { Length: > 0 } hit && hit.Trim().ToLowerInvariant() is not ("rect" or "none"))
            Add(issues, "DP514", $"{eat}.hit", $"hit '{el.Hit}' 非法（允许：空 / rect / none）");
        if (el.Pivot != null && (!double.IsFinite(el.Pivot.X) || !double.IsFinite(el.Pivot.Y)
            || el.Pivot.X < 0 || el.Pivot.X > 1 || el.Pivot.Y < 0 || el.Pivot.Y > 1))
            Add(issues, "DP511", $"{eat}.pivot", "pivot 坐标必须在 [0, 1]");
        if (el.Transform != null)
        {
            var t = el.Transform;
            if (!double.IsFinite(t.Rotate) || !double.IsFinite(t.Scale) || !double.IsFinite(t.TranslateX)
                || !double.IsFinite(t.TranslateY) || !double.IsFinite(t.Opacity)
                || t.Scale <= 0 || t.Scale > 16 || t.Opacity < 0 || t.Opacity > 1)
                Add(issues, "DP511", $"{eat}.transform", "transform 数值越界（scale>0 且 ≤16，opacity∈[0,1]，其余有限）");
        }
        if (el.Transition != null)
        {
            var tr = el.Transition;
            string easing = (tr.Easing ?? "").Trim();
            bool easeOk = easing.Length == 0
                || Array.Exists(WidgetSpecVocabulary.TransitionEasings, e => string.Equals(e, easing, StringComparison.OrdinalIgnoreCase));
            if (tr.Ms < 0 || tr.Ms > 60000)
                Add(issues, "DP512", $"{eat}.transition.ms", $"ms={tr.Ms} 超出 [0, 60000]");
            if (!easeOk)
                Add(issues, "DP512", $"{eat}.transition.easing", $"未知 easing '{tr.Easing}'");
            if (!double.IsFinite(tr.Wrap) || tr.Wrap < 0 || tr.Wrap > 360)
                Add(issues, "DP512", $"{eat}.transition.wrap", $"wrap={tr.Wrap} 超出 [0, 360]");
        }

        // ---- 矢量图元（R3）----
        if (isShape)
        {
            if (!IsValidColor(el.Fill)) Add(issues, "DP515", $"{eat}.fill", $"颜色 '{el.Fill}' 非法（令牌或 #RRGGBB/#AARRGGBB）");
            if (!IsValidColor(el.Stroke)) Add(issues, "DP515", $"{eat}.stroke", $"颜色 '{el.Stroke}' 非法（令牌或 #RRGGBB/#AARRGGBB）");
            if (!double.IsFinite(el.StrokeWidth) || el.StrokeWidth < 0 || el.StrokeWidth > 256)
                Add(issues, "DP515", $"{eat}.strokeWidth", $"strokeWidth={el.StrokeWidth} 非法");
            if (!double.IsFinite(el.Radius) || el.Radius < 0 || el.Radius > 4096)
                Add(issues, "DP515", $"{eat}.radius", $"radius={el.Radius} 非法");
            if (!double.IsFinite(el.StartAngle) || !double.IsFinite(el.SweepAngle))
                Add(issues, "DP515", $"{eat}.startAngle", "角度必须为有限数值");
            if (el.Points != null)
            {
                if (el.Points.Count > 256) Add(issues, "DP515", $"{eat}.points", "顶点数不得超过 256");
                else foreach (var pt in el.Points)
                {
                    if (pt == null || !double.IsFinite(pt.X) || !double.IsFinite(pt.Y) || pt.X < 0 || pt.X > 1 || pt.Y < 0 || pt.Y > 1)
                    { Add(issues, "DP515", $"{eat}.points", "顶点坐标必须在 [0, 1]"); break; }
                }
            }
            if (el.LineCap is { Length: > 0 } cap
                && Array.FindIndex(WidgetSpecVocabulary.LineCaps, c => string.Equals(c, cap.Trim(), StringComparison.OrdinalIgnoreCase)) < 0)
                Add(issues, "DP515", $"{eat}.lineCap", $"未知 lineCap '{el.LineCap}'（round / flat / square）");
        }

        // ---- 序列帧（R3）----
        if (isSprite)
        {
            var sp = el.Sprite;
            if (sp == null)
                Add(issues, "DP516", $"{eat}.sprite", "sprite 元素必须声明 sprite 对象");
            else
            {
                if (string.IsNullOrWhiteSpace(sp.Asset))
                    Add(issues, "DP516", $"{eat}.sprite.asset", "sprite.asset 必填（assets/ 图片）");
                else ValidateAssetReference(sp.Asset, $"{eat}.sprite.asset", issues);
                if (sp.FrameCount < 1 || sp.FrameCount > 512)
                    Add(issues, "DP516", $"{eat}.sprite.frameCount", $"frameCount={sp.FrameCount} 超出 [1, 512]");
                if (!double.IsFinite(sp.Fps) || sp.Fps < 0.1 || sp.Fps > 60)
                    Add(issues, "DP516", $"{eat}.sprite.fps", $"fps={sp.Fps} 超出 [0.1, 60]");
                if (sp.FrameW < 0 || sp.FrameH < 0)
                    Add(issues, "DP516", $"{eat}.sprite.frameW", "frameW/frameH 不能为负");
            }
        }
    }

    private static readonly string[] ColorTokens = { "text", "muted", "accent", "error", "danger" };

    private static bool IsValidColor(string? color)
    {
        if (string.IsNullOrWhiteSpace(color)) return true;
        string c = color.Trim();
        foreach (var t in ColorTokens)
            if (string.Equals(t, c, StringComparison.OrdinalIgnoreCase)) return true;
        if (c[0] != '#') return false;
        string hex = c[1..];
        if (hex.Length != 6 && hex.Length != 8) return false;
        for (int i = 0; i < hex.Length; i++)
            if (!Uri.IsHexDigit(hex[i])) return false;
        return true;
    }

    private static void ValidateAssetReference(string? raw, string at, List<LintIssue> issues)
    {
        if (!WidgetAssetRef.TryNormalize(raw, out _, out string reason))
            Add(issues, "DP501", at, $"{reason}（'{raw}'）");
    }

    /// <summary>
    /// 收集 UI 帧（含条目元素与图标映射）中声明的全部资源引用，供包级资产审计使用。
    /// 运行期 provider 也可引用额外资源，因此包级审计只检查引用存在，不要求资源都被静态引用。
    /// </summary>
    public static List<string> CollectAssetRefs(WidgetPackageManifest m)
    {
        var refs = new SortedSet<string>(StringComparer.Ordinal);
        void AddRef(string? raw)
        {
            if (WidgetAssetRef.TryNormalize(raw, out string p, out _)) refs.Add(p);
        }
        if (m.Icons != null)
            foreach (var kv in m.Icons) AddRef(kv.Value);
        if (m.Ui?.Items != null)
        {
            foreach (var it in m.Ui.Items)
            {
                if (it?.Elements == null) continue;
                foreach (var el in it.Elements)
                {
                    if (el == null) continue;
                    AddRef(el.Asset);
                    if (el.Sprite != null) AddRef(el.Sprite.Asset);
                }
            }
        }
        return refs.ToList();
    }

    private static void ValidateUi(WidgetPackageManifest m, List<LintIssue> issues)
    {
        var ui = m.Ui!;
        var local = LocalIconAliases(m);
        if (!string.IsNullOrWhiteSpace(ui.Icon) && !IsKnownIcon(ui.Icon, local))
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
                if (!string.IsNullOrWhiteSpace(it.Icon) && !IsKnownIcon(it.Icon, local))
                    Add(issues, "DP204", $"{at}.icon", $"未知图标别名 '{it.Icon}'");
                ValidateCommandId($"{at}.commandId", it.CommandId, issues, "DP205");
                ValidateLayout(at, it.SpanCols, it.SpanRows, it.CellAnchor, issues);
                if (it.Elements == null) continue;
                for (int j = 0; j < it.Elements.Count; j++)
                {
                    var el = it.Elements[j];
                    string eat = $"{at}.elements[{j}]";
                    if (el == null) { Add(issues, "DP209", eat, "不能为空"); continue; }
                    if (!string.IsNullOrWhiteSpace(el.Icon) && !IsKnownIcon(el.Icon, local))
                        Add(issues, "DP210", $"{eat}.icon", $"未知图标别名 '{el.Icon}'");
                    if (!string.IsNullOrWhiteSpace(el.CellAnchor) && !WidgetLayoutSpec.IsAllowedCellAnchor(el.CellAnchor))
                        Add(issues, "DP211", $"{eat}.cellAnchor", $"未知锚点 '{el.CellAnchor}'（允许：{string.Join("/", WidgetLayoutSpec.AllowedCellAnchors)}）");
                    string units = (el.Units ?? "").Trim().ToLowerInvariant();
                    if (units.Length > 0 && units != "cell" && units != "px")
                        Add(issues, "DP212", $"{eat}.units", "仅支持 cell / px");
                    ValidateCommandId($"{eat}.commandId", el.CommandId, issues, "DP213");
                    ValidateElementVisual(el, eat, issues);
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
                if (string.IsNullOrWhiteSpace(sl.Icon) || !IsKnownIcon(sl.Icon, local))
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
                if (string.IsNullOrWhiteSpace(b.Icon) || !IsKnownIcon(b.Icon, local))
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
                // 选项源由插件 provider 覆写 ResolveOptionSource 提供（框架中立，只增不改）：
                // 引擎不再硬编码业务源名，此处仅校验形式（点分标识符）；未覆写时运行时为空列表。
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
                if (!string.IsNullOrWhiteSpace(e.Icon) && !IsKnownIcon(e.Icon, LocalIconAliases(m)))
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

    /// <summary>包级资源审计（目录形态）：清点 assets/ 下全部文件并校验配额、扩展名与引用存在性。</summary>
    public static List<LintIssue> ValidateDirectoryAssets(string dir, WidgetPackageManifest m)
    {
        var files = new Dictionary<string, long>(StringComparer.Ordinal);
        string assetsDir = Path.Combine(dir, "assets");
        if (Directory.Exists(assetsDir))
        {
            foreach (var file in Directory.EnumerateFiles(assetsDir, "*", SearchOption.AllDirectories))
            {
                string rel = "assets/" + Path.GetRelativePath(assetsDir, file).Replace('\\', '/');
                long len = 0;
                try { len = new FileInfo(file).Length; } catch { /* 读取失败按 0 计 */ }
                files[rel] = len;
            }
        }
        return ValidateAssetTree(m, files);
    }

    /// <summary>包级资源审计（zip 形态）：清点 zip 内 assets/** 条目并校验配额、扩展名与引用存在性。</summary>
    public static List<LintIssue> ValidateZipAssets(string zipPath, WidgetPackageManifest m)
    {
        var files = new Dictionary<string, long>(StringComparer.Ordinal);
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            foreach (var e in zip.Entries)
            {
                string name = e.FullName.Replace('\\', '/');
                if (name.EndsWith('/')) continue;
                if (!name.StartsWith(WidgetAssetRef.RootPrefix, StringComparison.Ordinal)) continue;
                files[name] = e.Length;
            }
        }
        catch
        {
            return new List<LintIssue>();
        }
        return ValidateAssetTree(m, files);
    }

    private static List<LintIssue> ValidateAssetTree(WidgetPackageManifest m, IReadOnlyDictionary<string, long> files)
    {
        var issues = new List<LintIssue>();
        if (files.Count > WidgetAssetLimits.MaxFiles)
            Add(issues, "DP509", "assets", $"资源文件数 {files.Count} 超过上限 {WidgetAssetLimits.MaxFiles}");
        long total = 0;
        foreach (var kv in files.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            total += kv.Value;
            if (!WidgetAssetRef.HasAllowedExtension(kv.Key))
                Add(issues, "DP503", kv.Key, $"不支持的资源类型 '{Path.GetExtension(kv.Key)}'（允许：{string.Join(" / ", WidgetAssetLimits.AllowedExtensions)}）");
            else if (!WidgetAssetRef.TryNormalize(kv.Key, out _, out string reason))
                Add(issues, "DP501", kv.Key, reason);
            if (kv.Value > WidgetAssetLimits.MaxFileBytes)
                Add(issues, "DP509", kv.Key, $"资源文件 {kv.Value} 字节超过单文件上限 {WidgetAssetLimits.MaxFileBytes}");
        }
        if (total > WidgetAssetLimits.MaxTotalBytes)
            Add(issues, "DP509", "assets", $"资源总量 {total} 字节超过上限 {WidgetAssetLimits.MaxTotalBytes}");
        foreach (var reference in CollectAssetRefs(m))
            if (!files.ContainsKey(reference))
                Add(issues, "DP502", reference, $"引用的资源 '{reference}' 在包内不存在");
        return issues;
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
                string json = File.ReadAllText(manifestPath);
                issues.AddRange(LintJsonIssues(json));
                var manifest = TryDeserialize(json);
                if (manifest != null) issues.AddRange(ValidateDirectoryAssets(path, manifest));
                return issues;
            }
            if (!File.Exists(path))
            {
                Add(issues, "DP702", "", "文件不存在");
                return issues;
            }
            if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                using var zip = ZipFile.OpenRead(path);
                var entry = zip.GetEntry(WidgetPackageReader.ManifestEntry);
                if (entry == null)
                {
                    Add(issues, "DP703", "", "package missing manifest.json");
                    return issues;
                }
                using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
                string json = reader.ReadToEnd();
                issues.AddRange(LintJsonIssues(json));
                var manifest = TryDeserialize(json);
                if (manifest != null)
                {
                    if (string.IsNullOrWhiteSpace(manifest.Id)) manifest.Id = Path.GetFileNameWithoutExtension(path);
                    issues.AddRange(ValidateZipAssets(path, manifest));
                }
                return issues;
            }
            string text = File.ReadAllText(path);
            issues.AddRange(LintJsonIssues(text));
            var fileManifest = TryDeserialize(text);
            if (fileManifest != null)
            {
                string dir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
                issues.AddRange(ValidateDirectoryAssets(dir, fileManifest));
            }
            return issues;
        }
        catch (Exception ex)
        {
            Add(issues, "DP703", "", $"读取失败: {ex.Message}");
            return issues;
        }
    }

    private static WidgetPackageManifest? TryDeserialize(string json)
    {
        try { return JsonSerializer.Deserialize(json, PackageJsonContext.Default.WidgetPackageManifest); }
        catch { return null; }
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
