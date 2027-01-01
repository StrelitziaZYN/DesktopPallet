using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DesktopPallet.Core.Widgets;

namespace DesktopPallet.SpecCheck;

/// <summary>
/// 规范一致性校验 + 文档生成（D2-02/D2-03）。
/// 校验：C# 词汇表/图标/锚点 ↔ JSON Schema 枚举；lint 错误码 ↔ 错误码目录；schema 字段在 spec 中有说明；生成文档未漂移。
/// 用法：SpecCheck            （只校验）
///       SpecCheck --write    （重新生成 docs/spec-fields.md 与 docs/errors.md 后再校验）
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        bool write = args.Contains("--write");
        string root = FindRepoRoot();
        var failures = new List<string>();

        string schemaPath = Path.Combine(root, "docs", "schema", "widget-manifest.schema.json");
        string specPath = Path.Combine(root, "docs", "plugin-spec-v1.md");
        string linterPath = Path.Combine(root, "src", "DesktopPallet.Core", "Widgets", "WidgetSpecLinter.cs");
        string fieldsDocPath = Path.Combine(root, "docs", "spec-fields.md");
        string errorsDocPath = Path.Combine(root, "docs", "errors.md");

        using var doc = JsonDocument.Parse(File.ReadAllText(schemaPath));
        var schema = doc.RootElement;
        string specText = File.Exists(specPath) ? File.ReadAllText(specPath) : "";

        // 1. 枚举双向一致
        CompareEnum(schema, failures, "settingField.type", "$defs.settingField.properties.type.enum", WidgetSpecVocabulary.SettingTypes);
        CompareEnum(schema, failures, "dialogElement.type", "$defs.dialogElement.properties.type.enum", WidgetSpecVocabulary.DialogElementTypes);
        CompareEnum(schema, failures, "dialogElement.bind", "$defs.dialogElement.properties.bind.enum", WidgetSpecVocabulary.DialogBinds, allowEmpty: true);
        CompareEnum(schema, failures, "provider.kind", "properties.provider.properties.kind.enum", WidgetSpecVocabulary.ProviderKinds);
        CompareEnum(schema, failures, "iconAlias", "$defs.iconAlias.anyOf.0.enum", WidgetLayoutSpec.AllowedIcons);
        CompareEnum(schema, failures, "cellAnchor", "$defs.cellAnchor.enum", WidgetLayoutSpec.AllowedCellAnchors);
        CompareEnum(schema, failures, "frameElement.type", "$defs.frameElement.properties.type.enum", WidgetSpecVocabulary.ElementTypes);
        CompareEnum(schema, failures, "frameElement.fit", "$defs.frameElement.properties.fit.enum", WidgetSpecVocabulary.ImageFits);
        CompareEnum(schema, failures, "frameElement.tint", "$defs.frameElement.properties.tint.enum", WidgetSpecVocabulary.ImageTintTokens);

        // 2. optionsSource 由白名单改为点分标识符 pattern
        var opt = Resolve(schema, "$defs.settingField.properties.optionsSource");
        if (opt.HasValue && opt.Value.ValueKind == JsonValueKind.Object)
        {
            if (opt.Value.TryGetProperty("enum", out _))
                failures.Add("schema: settingField.optionsSource 不应是 enum（linter 允许任意点分标识符，应改为 pattern）");
            string pattern = opt.Value.TryGetProperty("pattern", out var p) ? p.GetString() ?? "" : "";
            if (!string.Equals(pattern, WidgetSpecVocabulary.OptionSourcePattern, StringComparison.Ordinal))
                failures.Add($"schema: settingField.optionsSource.pattern = '{pattern}' 与词汇表 '{WidgetSpecVocabulary.OptionSourcePattern}' 不一致");
        }
        else failures.Add("schema: 找不到 $defs.settingField.properties.optionsSource");

        // 3. lint 错误码 ↔ 错误码目录
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in Regex.Matches(File.ReadAllText(linterPath), "\"(DP\\d{3})\""))
            used.Add(m.Groups[1].Value);
        var catalogDp = LintIssueCatalog.All.Where(i => i.Code.StartsWith("DP", StringComparison.Ordinal)).Select(i => i.Code).ToHashSet(StringComparer.Ordinal);
        foreach (var code in used.Where(c => !catalogDp.Contains(c)))
            failures.Add($"lint code {code} 出现在 WidgetSpecLinter.cs 但未登记到 LintIssueCatalog");
        foreach (var code in catalogDp.Where(c => !used.Contains(c)))
            failures.Add($"LintIssueCatalog 登记了 {code} 但 WidgetSpecLinter.cs 未使用（死条目）");

        // 4. schema 字段在 spec 中有反引号提及
        string[] containers =
        {
            "", "$defs.ui", "$defs.frameItem", "$defs.frameElement", "$defs.frameSlot",
            "$defs.fontScale", "$defs.scrollbar", "$defs.extensionButton", "$defs.animDef",
            "$defs.textStyle", "$defs.iconBadge",
            "$defs.settings", "$defs.settingField", "$defs.dialog", "$defs.dialogElement",
            "properties.provider",
        };
        foreach (var c in containers)
        {
            var props = c.Length == 0 ? schema.GetProperty("properties") : TryGetObject(Resolve(schema, c), "properties");
            if (props == null) { failures.Add($"schema 路径不存在或缺少 properties：{c}"); continue; }
            foreach (var prop in props.Value.EnumerateObject())
            {
                var token = new Regex("(?<![A-Za-z0-9_])" + Regex.Escape(prop.Name) + "(?![A-Za-z0-9_])");
                if (!token.IsMatch(specText))
                    failures.Add($"schema 字段 '{prop.Name}'（{c}）未在 docs/plugin-spec-v1.md 中出现（字段无说明）");
            }
        }

        // 5. 生成文档并校验未漂移
        string fieldsDoc = GenerateFieldsDoc(schema);
        string errorsDoc = GenerateErrorsDoc();
        if (write)
        {
            File.WriteAllText(fieldsDocPath, fieldsDoc, new UTF8Encoding(false));
            File.WriteAllText(errorsDocPath, errorsDoc, new UTF8Encoding(false));
        }
        CheckGenerated(failures, fieldsDocPath, fieldsDoc, "docs/spec-fields.md");
        CheckGenerated(failures, errorsDocPath, errorsDoc, "docs/errors.md");

        if (failures.Count == 0)
        {
            Console.WriteLine($"speccheck ok: {used.Count} lint codes, 9 enums, 2 generated docs{(write ? " (written)" : "")}");
            return 0;
        }
        Console.Error.WriteLine($"speccheck failed: {failures.Count} problem(s)");
        foreach (var f in failures) Console.Error.WriteLine("  - " + f);
        return 1;
    }

    private static void CheckGenerated(List<string> failures, string path, string expected, string label)
    {
        string actual = File.Exists(path) ? File.ReadAllText(path) : "";
        if (!string.Equals(Normalize(actual), Normalize(expected), StringComparison.Ordinal))
            failures.Add($"{label} 已过期（运行 tools/SpecCheck --write 重新生成）");
    }

    private static string Normalize(string s) => s.Replace("\r\n", "\n").TrimEnd('\n');

    private static void CompareEnum(JsonElement schema, List<string> failures, string label, string path, string[] expected, bool allowEmpty = false)
    {
        var node = Resolve(schema, path);
        if (!node.HasValue || node.Value.ValueKind != JsonValueKind.Array)
        {
            failures.Add($"schema: 找不到枚举 {label}（{path}）");
            return;
        }
        var schemaVals = node.Value.EnumerateArray().Select(e => e.GetString() ?? "").ToList();
        var expectedSet = new HashSet<string>(expected, StringComparer.Ordinal);
        foreach (var v in expected)
            if (!schemaVals.Contains(v, StringComparer.Ordinal))
                failures.Add($"schema 缺少 {label} 取值 '{v}'（C# 词汇表已包含）");
        foreach (var v in schemaVals)
        {
            if (allowEmpty && v.Length == 0) continue;
            if (!expectedSet.Contains(v))
                failures.Add($"C# 词汇表缺少 {label} 取值 '{v}'（schema 已包含）");
        }
    }

    private static void CompareKeys(JsonElement schema, List<string> failures, string label, string path, string[] expected)
    {
        var props = TryGetObject(Resolve(schema, path), "properties");
        if (props == null) { failures.Add($"schema: 找不到对象 {label}（{path}）"); return; }
        var schemaKeys = props.Value.EnumerateObject().Select(p => p.Name).ToList();
        foreach (var k in expected)
            if (!schemaKeys.Contains(k, StringComparer.Ordinal))
                failures.Add($"schema 缺少 {label} 键 '{k}'（C# 词表已包含）");
        foreach (var k in schemaKeys)
            if (!expected.Contains(k, StringComparer.Ordinal))
                failures.Add($"C# 词表缺少 {label} 键 '{k}'（schema 已包含）");
    }

    private static JsonElement? Resolve(JsonElement root, string path)
    {
        var cur = root;
        foreach (var seg in path.Split('.'))
        {
            if (cur.ValueKind == JsonValueKind.Array && int.TryParse(seg, out int idx))
            {
                if (idx < 0 || idx >= cur.GetArrayLength()) return null;
                cur = cur[idx];
            }
            else if (cur.ValueKind == JsonValueKind.Object && cur.TryGetProperty(seg, out var next))
            {
                cur = next;
            }
            else return null;
        }
        return cur;
    }

    private static JsonElement? TryGetObject(JsonElement? node, string name)
    {
        if (!node.HasValue || node.Value.ValueKind != JsonValueKind.Object) return null;
        return node.Value.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : null;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "DesktopPallet.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("找不到仓库根目录（DesktopPallet.sln）");
    }

    // ---------------- 文档生成 ----------------

    private static string GenerateErrorsDoc()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# 校验错误码目录");
        sb.AppendLine();
        sb.AppendLine("> 本文件由 `tools/SpecCheck --write` 根据 `src/DesktopPallet.Core/Widgets/LintIssue.cs` 的 `LintIssueCatalog` 生成，请勿手改。");
        sb.AppendLine("> `dp lint --json` 的每个 issue 形如 `{ code, severity, path, message, hint }`；`path` 为字段路径（如 `ui.primitives[0].type`）。");
        sb.AppendLine();
        (string Prefix, string Title)[] groups =
        {
            ("DP1", "manifest 顶层（DP1xx）"),
            ("DP2", "ui 与内容原语（DP2xx）"),
            ("DP3", "settings（DP3xx）"),
            ("DP4", "dialogs（DP4xx）"),
            ("DP5", "资源与图片元素（DP5xx）"),
            ("DP6", "provider（DP6xx）"),
            ("DP7", "文件读取与解析（DP7xx）"),
            ("CLI", "命令行（CLIxxx）"),
        };
        foreach (var (prefix, title) in groups)
        {
            var items = LintIssueCatalog.All.Where(i => i.Code.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            if (items.Count == 0) continue;
            sb.AppendLine($"## {title}");
            sb.AppendLine();
            sb.AppendLine("| 错误码 | 含义 | 修复提示 |");
            sb.AppendLine("| ---- | ---- | ---- |");
            foreach (var i in items)
                sb.AppendLine($"| `{i.Code}` | {Cell(i.Title)} | {Cell(i.Hint)} |");
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static string GenerateFieldsDoc(JsonElement schema)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# manifest 字段速查");
        sb.AppendLine();
        sb.AppendLine("> 本文件由 `tools/SpecCheck --write` 根据 `docs/schema/widget-manifest.schema.json` 生成，请勿手改。");
        sb.AppendLine("> 语义与示例见 `docs/plugin-spec-v1.md`；错误码见 `docs/errors.md`。");
        sb.AppendLine();

        var required = new HashSet<string>(StringComparer.Ordinal);
        if (schema.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.Array)
            foreach (var r in req.EnumerateArray()) required.Add(r.GetString() ?? "");

        sb.AppendLine("## 顶层字段");
        sb.AppendLine();
        AppendPropsTable(sb, schema.GetProperty("properties"), required);
        sb.AppendLine();

        if (schema.TryGetProperty("$defs", out var defs))
        {
            foreach (var def in defs.EnumerateObject())
            {
                if (def.Value.ValueKind != JsonValueKind.Object) continue;
                if (!def.Value.TryGetProperty("properties", out var props) || props.ValueKind != JsonValueKind.Object) continue;
                sb.AppendLine($"## `{def.Name}`");
                sb.AppendLine();
                if (def.Value.TryGetProperty("description", out var desc))
                {
                    sb.AppendLine(Cell(desc.GetString() ?? ""));
                    sb.AppendLine();
                }
                AppendPropsTable(sb, props, null);
                sb.AppendLine();
            }
        }
        return sb.ToString();
    }

    private static void AppendPropsTable(StringBuilder sb, JsonElement props, HashSet<string>? required)
    {
        sb.AppendLine("| 字段 | 类型 | 必填 | 约束 | 说明 |");
        sb.AppendLine("| ---- | ---- | ---- | ---- | ---- |");
        foreach (var p in props.EnumerateObject())
        {
            var v = p.Value;
            string name = p.Name.Length == 0 ? "（空串）" : "`" + p.Name + "`";
            string type = TypeOf(v);
            string req = required == null ? "" : required.Contains(p.Name) ? "是" : "否";
            string constraints = ConstraintsOf(v);
            string desc = v.ValueKind == JsonValueKind.Object && v.TryGetProperty("description", out var d) ? Cell(d.GetString() ?? "") : "";
            sb.AppendLine($"| {name} | {Cell(type)} | {req} | {Cell(constraints)} | {desc} |");
        }
    }

    private static string TypeOf(JsonElement p)
    {
        if (p.ValueKind != JsonValueKind.Object) return "";
        if (p.TryGetProperty("$ref", out var r)) return (r.GetString() ?? "").Split('/').Last();
        if (p.TryGetProperty("anyOf", out var any) || p.TryGetProperty("oneOf", out any))
            return string.Join(" / ", any.EnumerateArray().Select(TypeOf).Where(t => t.Length > 0).Distinct());
        if (p.TryGetProperty("enum", out var en)) return "enum";
        if (p.TryGetProperty("const", out var c)) return "const " + c.GetRawText();
        if (p.TryGetProperty("type", out var t))
        {
            string type = t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : t.GetRawText();
            if (type == "array" && p.TryGetProperty("items", out var items)) return "array<" + TypeOf(items) + ">";
            return type;
        }
        return "";
    }

    private static string ConstraintsOf(JsonElement p)
    {
        if (p.ValueKind != JsonValueKind.Object) return "";
        var parts = new List<string>();
        if (p.TryGetProperty("enum", out var en) && en.ValueKind == JsonValueKind.Array)
            parts.Add("取值：" + string.Join(" / ", en.EnumerateArray().Select(e => e.GetString() ?? "")));
        if (p.TryGetProperty("const", out var c)) parts.Add("= " + c.GetRawText());
        if (p.TryGetProperty("pattern", out var pat)) parts.Add("pattern `" + (pat.GetString() ?? "") + "`");
        if (p.TryGetProperty("minimum", out var min)) parts.Add("min " + min.GetRawText());
        if (p.TryGetProperty("maximum", out var max)) parts.Add("max " + max.GetRawText());
        if (p.TryGetProperty("minLength", out var ml)) parts.Add("minLength " + ml.GetRawText());
        if (p.TryGetProperty("default", out var def)) parts.Add("默认 " + def.GetRawText());
        return string.Join("；", parts);
    }

    private static string Cell(string s) => s.Replace("\r", " ").Replace("\n", " ").Replace("|", "\\|").Trim();
}
