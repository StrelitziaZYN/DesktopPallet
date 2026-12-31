using System.Globalization;
using System.Text;
using System.Text.Json;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Render;

namespace DesktopPallet.Cli;

/// <summary>
/// dp test（D1-06）：快照回归。
/// 读取 <c>&lt;dir&gt;/preview/cases.json</c>（或 <c>&lt;dir&gt;/cases.json</c> / 直接指定 cases.json），
/// 对每个用例调用无头渲染，先比对渲染文档（结构 + 关键几何），再比对 PNG 像素（容差 + 差异图）；
/// 基线存放在 <c>&lt;baseDir&gt;/__snapshots__/&lt;case&gt;.json|.png</c>；<c>--update</c> 重写基线。
/// 退出码：0 全部通过（或更新成功）｜1 测试失败｜2 用法错误｜4 环境/配置错误。
/// </summary>
internal static class TestCommand
{
    private const string DefaultSnapshotsDir = "__snapshots__";

    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        bool json = false, update = false, verbose = false;
        string? input = null;
        var only = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            switch (a)
            {
                case "--json":
                    json = true;
                    continue;
                case "--update":
                    update = true;
                    continue;
                case "--verbose":
                    verbose = true;
                    continue;
                case "--case":
                    if (i + 1 >= args.Length) return Usage(stderr, json, "缺少参数值：--case <name>");
                    only.Add(args[++i]);
                    continue;
            }
            if (a.StartsWith('-')) return Usage(stderr, json, $"未知参数 '{a}'");
            if (input != null) return Usage(stderr, json, "test 只接受一个路径参数（目录或 cases.json）");
            input = a;
        }

        if (input == null) input = ".";

        string baseDir, casesFile;
        try
        {
            (baseDir, casesFile) = ResolveCasesFile(input);
        }
        catch (TestConfigException ex)
        {
            return Fail(stderr, json, input, "CLI004", ex.Message, Cli.ExitEnv);
        }

        List<CaseDef> cases;
        try
        {
            cases = ParseCases(casesFile, baseDir);
        }
        catch (TestConfigException ex)
        {
            return Fail(stderr, json, DisplayPath(casesFile), "CLI004", ex.Message, Cli.ExitEnv);
        }

        if (only.Count > 0)
        {
            var names = new HashSet<string>(cases.Select(c => c.Name), StringComparer.Ordinal);
            var missing = only.Where(n => !names.Contains(n)).ToList();
            if (missing.Count > 0)
                return Usage(stderr, json, $"未找到用例：{string.Join(", ", missing)}（可用：{string.Join(", ", cases.Select(c => c.Name))}）");
            var want = new HashSet<string>(only, StringComparer.Ordinal);
            cases = cases.Where(c => want.Contains(c.Name)).ToList();
        }

        string snapshotsDir = Path.Combine(baseDir, DefaultSnapshotsDir);
        string casesFileDisplay = DisplayPath(casesFile);
        string snapshotsRel = RelativeTo(baseDir, snapshotsDir);

        var results = new List<CaseResult>(cases.Count);
        foreach (var def in cases)
        {
            var r = RunCase(def, baseDir, snapshotsDir, update, verbose ? msg => stderr.WriteLine($"[test:{def.Name}] {msg}") : null);
            results.Add(r);
            if (json) continue;
            if (r.Ok)
            {
                if (r.Status == "updated")
                    stdout.WriteLine($"  updated  {def.Name} -> {r.JsonSnapshotRel}, {r.PngSnapshotRel}");
                else
                    stdout.WriteLine($"  ok       {def.Name}");
            }
            else
            {
                stderr.WriteLine($"  FAIL     {def.Name}");
                PrintFailureDetails(stderr, r);
            }
        }

        int total = results.Count;
        int failed = results.Count(r => !r.Ok);
        int updated = results.Count(r => r.Ok && r.Status == "updated");
        int passed = total - failed - updated;
        bool okAll = failed == 0;

        var issues = new List<LintIssue>();
        foreach (var r in results.Where(r => !r.Ok))
            issues.AddRange(r.Issues);

        if (json)
        {
            CliOutput.WriteEnvelope(Console.OpenStandardOutput(), "test", casesFileDisplay, okAll, issues, w =>
            {
                w.WriteString("casesFile", RelativeTo(baseDir, casesFile));
                w.WriteString("snapshotsDir", snapshotsRel);
                w.WriteBoolean("update", update);
                w.WritePropertyName("summary");
                w.WriteStartObject();
                w.WriteNumber("total", total);
                w.WriteNumber("passed", passed);
                w.WriteNumber("failed", failed);
                w.WriteNumber("updated", updated);
                w.WriteEndObject();
                w.WritePropertyName("cases");
                w.WriteStartArray();
                foreach (var r in results) WriteCaseResult(w, r);
                w.WriteEndArray();
            });
        }
        else
        {
            string summary = update
                ? $"{updated} updated, {passed} passed, {failed} failed (total {total})"
                : $"{passed} passed, {failed} failed (total {total})";
            if (okAll) stdout.WriteLine($"test ok: {summary} ({casesFileDisplay})");
            else stderr.WriteLine($"test failed: {summary} ({casesFileDisplay})");
        }

        if (okAll) return Cli.ExitOk;
        bool envOnly = results.Where(r => !r.Ok).All(r => r.EnvError);
        return envOnly ? Cli.ExitEnv : Cli.ExitLintFailed;
    }

    // ---------------- 用例执行 ----------------

    private static CaseResult RunCase(CaseDef def, string baseDir, string snapshotsDir, bool update, Action<string>? log)
    {
        string widgetAbs = Path.GetFullPath(Path.Combine(baseDir, def.Widget));
        string jsonPath = Path.Combine(snapshotsDir, def.Name + ".json");
        string pngPath = Path.Combine(snapshotsDir, def.Name + ".png");
        string diffPath = Path.Combine(snapshotsDir, def.Name + ".diff.png");
        var r = new CaseResult
        {
            Def = def,
            JsonSnapshotRel = RelativeTo(baseDir, jsonPath),
            PngSnapshotRel = RelativeTo(baseDir, pngPath),
        };

        RenderDocument doc;
        try
        {
            doc = HeadlessRenderer.Render(new RenderRequest
            {
                SourcePath = widgetAbs,
                Columns = def.Columns,
                Rows = def.Rows,
                Theme = def.Theme,
                Scale = def.Scale,
                FixturePath = def.FixturePath,
                InstanceConfigJson = def.InstanceConfigJson,
                Now = def.Now,
                Log = log,
            });
        }
        catch (RenderValidationException ex)
        {
            r.Ok = false;
            r.Status = "failed";
            foreach (var issue in ex.Issues)
            {
                r.Issues.Add(new LintIssue
                {
                    Code = issue.Code,
                    Severity = issue.Severity,
                    Path = $"cases/{def.Name}/{issue.Path}",
                    Message = issue.Message,
                    Hint = issue.Hint,
                });
            }
            r.FailureSummary = $"manifest 校验失败（{ex.Issues.Count} 项）：" + (ex.Issues.Count > 0 ? ex.Issues[0].Message : "");
            r.DetailLines.AddRange(ex.Issues.Take(8).Select(i => $"[{i.Code}] {i.Path}: {i.Message}"));
            if (ex.Issues.Count > 8) r.DetailLines.Add($"… 另有 {ex.Issues.Count - 8} 项校验错误");
            return r;
        }
        catch (HeadlessRenderException ex)
        {
            r.Ok = false;
            r.Status = "failed";
            r.EnvError = ex.Code == "CLI004";
            r.FailureSummary = ex.Message;
            r.Issues.Add(MakeIssue(ex.Code, $"cases/{def.Name}", ex.Message));
            return r;
        }
        catch (RenderArgumentException ex)
        {
            r.Ok = false;
            r.Status = "failed";
            r.EnvError = true;
            r.FailureSummary = ex.Message;
            r.Issues.Add(MakeIssue("CLI004", $"cases/{def.Name}", ex.Message));
            return r;
        }

        byte[] jsonBytes = RenderDocumentJson.ToUtf8Bytes(doc);
        byte[] pngBytes;
        try
        {
            pngBytes = RenderRasterizer.ToPng(doc);
        }
        catch (HeadlessRenderException ex)
        {
            r.Ok = false;
            r.Status = "failed";
            r.EnvError = ex.Code == "CLI004";
            r.FailureSummary = ex.Message;
            r.Issues.Add(MakeIssue(ex.Code, $"cases/{def.Name}", ex.Message));
            return r;
        }

        if (update)
        {
            try
            {
                Directory.CreateDirectory(snapshotsDir);
                File.WriteAllBytes(jsonPath, jsonBytes);
                File.WriteAllBytes(pngPath, pngBytes);
                TryDelete(diffPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                r.Ok = false;
                r.Status = "failed";
                r.EnvError = true;
                r.FailureSummary = "写入基线快照失败：" + ex.Message;
                r.Issues.Add(MakeIssue("CLI004", $"cases/{def.Name}", r.FailureSummary));
                return r;
            }
            r.Ok = true;
            r.Status = "updated";
            r.DetailLines.Add($"updated {r.JsonSnapshotRel} / {r.PngSnapshotRel}");
            return r;
        }

        // ---- 基线存在性 ----
        var missing = new List<string>();
        if (!File.Exists(jsonPath)) missing.Add(r.JsonSnapshotRel);
        if (!File.Exists(pngPath)) missing.Add(r.PngSnapshotRel);
        if (missing.Count > 0)
        {
            r.Ok = false;
            r.Status = "failed";
            r.MissingBaseline = true;
            r.FailureSummary = $"缺少基线快照：{string.Join(", ", missing)}（运行 dp test --update 生成基线）";
            r.Issues.Add(MakeIssue("CLI006", $"cases/{def.Name}", r.FailureSummary));
            return r;
        }

        // ---- 1) 结构比对（渲染文档 JSON） ----
        bool structureOk = true;
        try
        {
            string baselineJson = File.ReadAllText(jsonPath, Encoding.UTF8);
            string actualJson = Encoding.UTF8.GetString(jsonBytes);
            if (string.Equals(baselineJson, actualJson, StringComparison.Ordinal))
            {
                r.Structure = new SnapshotStructureResult { Ok = true };
            }
            else
            {
                r.Structure = SnapshotComparer.CompareJson(baselineJson, actualJson);
                structureOk = r.Structure.Ok;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            structureOk = false;
            r.StructureError = "基线 JSON 读取/解析失败：" + ex.Message;
        }

        // ---- 2) 像素比对（PNG 容差 + 差异图） ----
        bool pixelsOk = true;
        try
        {
            byte[] baselinePng = File.ReadAllBytes(pngPath);
            r.Pixels = SnapshotComparer.ComparePng(baselinePng, pngBytes, new SnapshotPixelOptions
            {
                ChannelTolerance = def.ChannelTolerance,
                MaxDiffPixelRatio = def.MaxDiffPixelRatio,
            });
            pixelsOk = r.Pixels.Ok;
            if (!pixelsOk && r.Pixels.DiffPng != null)
            {
                Directory.CreateDirectory(snapshotsDir);
                File.WriteAllBytes(diffPath, r.Pixels.DiffPng);
                r.DiffImageRel = RelativeTo(baseDir, diffPath);
            }
            else
            {
                TryDelete(diffPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            pixelsOk = false;
            r.PixelsError = "基线 PNG 读取/解码失败：" + ex.Message;
            TryDelete(diffPath);
        }

        if (structureOk && pixelsOk)
        {
            r.Ok = true;
            r.Status = "passed";
            return r;
        }

        r.Ok = false;
        r.Status = "failed";
        var parts = new List<string>();
        if (!structureOk)
        {
            if (r.Structure != null && !r.Structure.Ok)
            {
                var first = r.Structure.Diffs.Count > 0 ? r.Structure.Diffs[0] : null;
                parts.Add(first == null
                    ? $"渲染文档差异 {r.Structure.DiffCount} 处"
                    : $"渲染文档差异 {r.Structure.DiffCount} 处（{first.Path}: 期望 {first.Expected}，实际 {first.Actual}）");
                r.DetailLines.Add($"structure: {r.Structure.DiffCount} diff(s)" + (r.Structure.Truncated ? "（明细已截断）" : ""));
                foreach (var d in r.Structure.Diffs.Take(10))
                    r.DetailLines.Add($"  {d.Path}: expected {d.Expected}, actual {d.Actual}");
                if (r.Structure.DiffCount > 10) r.DetailLines.Add($"  … 另有 {r.Structure.DiffCount - 10} 处差异");
            }
            else
            {
                parts.Add(r.StructureError ?? "渲染文档差异");
                r.DetailLines.Add(r.StructureError ?? "渲染文档差异");
            }
        }
        if (!pixelsOk)
        {
            if (r.Pixels != null && !r.Pixels.Ok)
            {
                var p = r.Pixels;
                if (p.SizeMismatch)
                {
                    parts.Add($"PNG 尺寸不一致（基线 {p.BaselineWidth}x{p.BaselineHeight}，当前 {p.ActualWidth}x{p.ActualHeight}）");
                    r.DetailLines.Add($"pixels: size mismatch baseline {p.BaselineWidth}x{p.BaselineHeight}, actual {p.ActualWidth}x{p.ActualHeight}");
                }
                else
                {
                    parts.Add($"PNG 像素差异 {p.DifferingPixels}/{p.TotalPixels}（{Pct(p.DiffRatio)}）超过允许 {Pct(p.MaxDiffPixelRatio)}（单通道容差 {p.ChannelTolerance}，最大通道差 {p.MaxChannelDelta}）");
                    r.DetailLines.Add($"pixels: {p.DifferingPixels}/{p.TotalPixels} differ ({Pct(p.DiffRatio)} > allowed {Pct(p.MaxDiffPixelRatio)}), channel tolerance {p.ChannelTolerance}, max channel delta {p.MaxChannelDelta}");
                }
                if (r.DiffImageRel != null) r.DetailLines.Add($"diff image: {r.DiffImageRel}");
            }
            else
            {
                parts.Add(r.PixelsError ?? "PNG 像素差异");
                r.DetailLines.Add(r.PixelsError ?? "PNG 像素差异");
            }
        }

        r.FailureSummary = string.Join("；", parts);
        r.Issues.Add(MakeIssue("CLI006", $"cases/{def.Name}", r.FailureSummary));
        return r;
    }

    // ---------------- cases.json 解析 ----------------

    private static (string BaseDir, string CasesFile) ResolveCasesFile(string input)
    {
        string full = Path.GetFullPath(input);
        if (File.Exists(full))
        {
            if (!string.Equals(Path.GetFileName(full), "cases.json", StringComparison.OrdinalIgnoreCase))
                throw new TestConfigException($"指定的文件不是 cases.json：{input}");
            string parent = Path.GetDirectoryName(full) ?? full;
            string b = IsPreviewDir(parent) ? (Path.GetDirectoryName(parent) ?? parent) : parent;
            return (b, full);
        }
        if (Directory.Exists(full))
        {
            string p1 = Path.Combine(full, "preview", "cases.json");
            if (File.Exists(p1)) return (full, p1);
            string p2 = Path.Combine(full, "cases.json");
            if (File.Exists(p2)) return (full, p2);
            throw new TestConfigException($"未找到 cases.json（已查找：{DisplayPath(p1)}、{DisplayPath(p2)}）");
        }
        throw new TestConfigException($"路径不存在：{input}");
    }

    private static bool IsPreviewDir(string dir)
        => string.Equals(Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), "preview", StringComparison.OrdinalIgnoreCase);

    private static List<CaseDef> ParseCases(string casesFile, string baseDir)
    {
        string text;
        try
        {
            text = File.ReadAllText(casesFile, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new TestConfigException($"读取 cases.json 失败：{ex.Message}");
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
        }
        catch (JsonException ex)
        {
            throw new TestConfigException($"cases.json 解析失败：{ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new TestConfigException("cases.json 顶层必须是对象");

            foreach (var prop in root.EnumerateObject())
            {
                if (prop.Name.StartsWith('_')) continue;
                switch (prop.Name)
                {
                    case "version":
                        if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out int v) || v != 1)
                            throw new TestConfigException("cases.json 的 version 必须为 1");
                        break;
                    case "cases":
                        break;
                    default:
                        throw new TestConfigException($"cases.json 未知字段 '{prop.Name}'");
                }
            }
            if (!root.TryGetProperty("cases", out var arr) || arr.ValueKind != JsonValueKind.Array)
                throw new TestConfigException("cases.json 缺少 cases 数组");
            if (arr.GetArrayLength() == 0)
                throw new TestConfigException("cases.json 的 cases 为空");

            var list = new List<CaseDef>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int index = 0;
            foreach (var item in arr.EnumerateArray())
            {
                string at = $"cases[{index}]";
                if (item.ValueKind != JsonValueKind.Object)
                    throw new TestConfigException($"{at} 必须是对象");

                var c = new CaseDef();
                foreach (var prop in item.EnumerateObject())
                {
                    if (prop.Name.StartsWith('_')) continue;
                    var val = prop.Value;
                    switch (prop.Name)
                    {
                        case "name":
                            c.Name = RequireString(val, at, "name").Trim();
                            if (c.Name.Length == 0 || !IsSafeCaseName(c.Name))
                                throw new TestConfigException($"{at}.name 仅允许字母/数字/点/下划线/连字符，且以字母或数字开头：{c.Name}");
                            if (!seen.Add(c.Name))
                                throw new TestConfigException($"{at}.name 重复：{c.Name}");
                            break;
                        case "widget":
                            c.Widget = RequireString(val, at, "widget").Trim();
                            if (c.Widget.Length == 0) throw new TestConfigException($"{at}.widget 不能为空");
                            break;
                        case "size":
                        {
                            string s = RequireString(val, at, "size").Trim().ToLowerInvariant();
                            string[] parts = s.Split('x');
                            if (parts.Length != 2
                                || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int cols)
                                || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int rows)
                                || cols < 1 || cols > 12 || rows < 1 || rows > 16)
                                throw new TestConfigException($"{at}.size 格式应为 CxR（列 1..12，行 1..16）：{val.GetRawText()}");
                            c.Columns = cols;
                            c.Rows = rows;
                            break;
                        }
                        case "theme":
                        {
                            string t = RequireString(val, at, "theme").Trim().ToLowerInvariant();
                            if (t != "light" && t != "dark")
                                throw new TestConfigException($"{at}.theme 仅支持 light / dark：{t}");
                            c.Theme = t;
                            break;
                        }
                        case "scale":
                        {
                            if (val.ValueKind != JsonValueKind.Number || !val.TryGetDouble(out double sc)
                                || double.IsNaN(sc) || sc < HeadlessRenderer.MinScale || sc > HeadlessRenderer.MaxScale)
                                throw new TestConfigException($"{at}.scale 需为 [{HeadlessRenderer.MinScale}, {HeadlessRenderer.MaxScale}] 内的数字");
                            c.Scale = sc;
                            break;
                        }
                        case "instanceConfig":
                        {
                            if (val.ValueKind == JsonValueKind.Object)
                            {
                                c.InstanceConfigJson = val.GetRawText();
                            }
                            else if (val.ValueKind == JsonValueKind.String)
                            {
                                string v = val.GetString() ?? "";
                                string trimmed = v.Trim();
                                if (trimmed.StartsWith('{'))
                                {
                                    c.InstanceConfigJson = trimmed;
                                }
                                else
                                {
                                    string p = Path.GetFullPath(Path.Combine(baseDir, v));
                                    if (!File.Exists(p))
                                        throw new TestConfigException($"{at}.instanceConfig 文件不存在：{v}");
                                    try { c.InstanceConfigJson = File.ReadAllText(p, Encoding.UTF8); }
                                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                                    { throw new TestConfigException($"{at}.instanceConfig 读取失败：{ex.Message}"); }
                                }
                            }
                            else throw new TestConfigException($"{at}.instanceConfig 应为对象或文件路径字符串");
                            break;
                        }
                        case "dataFixtures":
                        {
                            string v = RequireString(val, at, "dataFixtures").Trim();
                            if (v.Length == 0) throw new TestConfigException($"{at}.dataFixtures 不能为空");
                            string p = Path.GetFullPath(Path.Combine(baseDir, v));
                            if (!File.Exists(p))
                                throw new TestConfigException($"{at}.dataFixtures 文件不存在：{v}");
                            c.FixturePath = p;
                            break;
                        }
                        case "now":
                        {
                            string v = RequireString(val, at, "now").Trim();
                            try { c.Now = HeadlessRenderer.NormalizeNow(v); }
                            catch (RenderArgumentException ex) { throw new TestConfigException($"{at}.now 非法：{ex.Message}"); }
                            break;
                        }
                        case "pixelTolerance":
                        {
                            if (val.ValueKind != JsonValueKind.Number || !val.TryGetInt32(out int tol) || tol < 0 || tol > 255)
                                throw new TestConfigException($"{at}.pixelTolerance 需为 [0, 255] 内的整数");
                            c.ChannelTolerance = tol;
                            break;
                        }
                        case "maxDiffPixelRatio":
                        {
                            if (val.ValueKind != JsonValueKind.Number || !val.TryGetDouble(out double ratio)
                                || double.IsNaN(ratio) || ratio < 0 || ratio > 1)
                                throw new TestConfigException($"{at}.maxDiffPixelRatio 需为 [0, 1] 内的数字");
                            c.MaxDiffPixelRatio = ratio;
                            break;
                        }
                        default:
                            throw new TestConfigException($"{at} 未知字段 '{prop.Name}'");
                    }
                }
                if (c.Name.Length == 0)
                    throw new TestConfigException($"{at} 缺少 name");
                list.Add(c);
                index++;
            }
            return list;
        }
    }

    private static string RequireString(JsonElement val, string at, string field)
    {
        if (val.ValueKind != JsonValueKind.String)
            throw new TestConfigException($"{at}.{field} 必须是字符串");
        return val.GetString() ?? "";
    }

    private static bool IsSafeCaseName(string name)
    {
        foreach (char ch in name)
        {
            bool ok = (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == '.' || ch == '_' || ch == '-';
            if (!ok) return false;
        }
        char first = name[0];
        return (first >= 'a' && first <= 'z') || (first >= 'A' && first <= 'Z') || (first >= '0' && first <= '9');
    }

    // ---------------- 输出 ----------------

    private static void WriteCaseResult(Utf8JsonWriter w, CaseResult r)
    {
        var def = r.Def;
        w.WriteStartObject();
        w.WriteString("name", def.Name);
        w.WriteBoolean("ok", r.Ok);
        w.WriteString("status", r.Status);
        w.WriteString("widget", def.Widget);
        w.WriteString("theme", def.Theme);
        if (def.Columns.HasValue && def.Rows.HasValue)
            w.WriteString("size", $"{def.Columns.Value}x{def.Rows.Value}");
        else
            w.WriteNull("size");
        w.WriteNumber("scale", def.Scale);
        w.WriteString("snapshotJson", r.JsonSnapshotRel);
        w.WriteString("snapshotPng", r.PngSnapshotRel);
        if (r.DiffImageRel != null) w.WriteString("diffImage", r.DiffImageRel); else w.WriteNull("diffImage");
        w.WriteBoolean("missingBaseline", r.MissingBaseline);
        if (r.FailureSummary != null) w.WriteString("message", r.FailureSummary); else w.WriteNull("message");

        w.WritePropertyName("structure");
        if (r.Structure == null)
        {
            w.WriteNullValue();
        }
        else
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", r.Structure.Ok);
            w.WriteNumber("diffCount", r.Structure.DiffCount);
            w.WriteBoolean("truncated", r.Structure.Truncated);
            w.WritePropertyName("diffs");
            w.WriteStartArray();
            foreach (var d in r.Structure.Diffs)
            {
                w.WriteStartObject();
                w.WriteString("path", d.Path);
                w.WriteString("expected", d.Expected);
                w.WriteString("actual", d.Actual);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }

        w.WritePropertyName("pixels");
        if (r.Pixels == null)
        {
            w.WriteNullValue();
        }
        else
        {
            var p = r.Pixels;
            w.WriteStartObject();
            w.WriteBoolean("ok", p.Ok);
            w.WriteBoolean("sizeMismatch", p.SizeMismatch);
            w.WriteNumber("width", p.Width);
            w.WriteNumber("height", p.Height);
            w.WriteNumber("baselineWidth", p.BaselineWidth);
            w.WriteNumber("baselineHeight", p.BaselineHeight);
            w.WriteNumber("actualWidth", p.ActualWidth);
            w.WriteNumber("actualHeight", p.ActualHeight);
            w.WriteNumber("channelTolerance", p.ChannelTolerance);
            w.WriteNumber("maxDiffPixelRatio", p.MaxDiffPixelRatio);
            w.WriteNumber("differingPixels", p.DifferingPixels);
            w.WriteNumber("totalPixels", p.TotalPixels);
            w.WriteNumber("diffRatio", Math.Round(p.DiffRatio, 6));
            w.WriteNumber("maxChannelDelta", p.MaxChannelDelta);
            w.WriteEndObject();
        }
        w.WriteEndObject();
    }

    private static void PrintFailureDetails(TextWriter w, CaseResult r)
    {
        if (r.DetailLines.Count > 0)
        {
            foreach (var line in r.DetailLines) w.WriteLine("      " + line);
        }
        else if (!string.IsNullOrEmpty(r.FailureSummary))
        {
            w.WriteLine("      " + r.FailureSummary);
        }
    }

    private static LintIssue MakeIssue(string code, string path, string message) => new()
    {
        Code = code,
        Severity = "error",
        Path = path,
        Message = message,
        Hint = LintIssueCatalog.HintOf(code),
    };

    private static string Pct(double ratio) => (ratio * 100).ToString("0.##", CultureInfo.InvariantCulture) + "%";

    private static string RelativeTo(string baseDir, string path)
        => Path.GetRelativePath(baseDir, path).Replace('\\', '/');

    private static string DisplayPath(string path)
    {
        try
        {
            string cwd = Environment.CurrentDirectory;
            string rel = Path.GetRelativePath(cwd, Path.GetFullPath(path));
            return rel.StartsWith("..", StringComparison.Ordinal) ? Path.GetFullPath(path) : rel.Replace('\\', '/');
        }
        catch
        {
            return path;
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* 旧差异图清理失败不影响测试结论 */ }
    }

    private static int Usage(TextWriter stderr, bool json, string message)
        => Cli.Usage(stderr, json, "test", message + "（用法：dp test [<dir | cases.json>] [--update] [--case <name>] [--json] [--verbose]）");

    private static int Fail(TextWriter stderr, bool json, string subject, string code, string message, int exitCode)
    {
        var issue = new LintIssue { Code = code, Severity = "error", Message = message, Hint = LintIssueCatalog.HintOf(code) };
        if (json)
            CliOutput.WriteEnvelope(Console.OpenStandardOutput(), "test", subject, false, new[] { issue });
        else
            stderr.WriteLine($"test failed: {message}");
        return exitCode;
    }

    // ---------------- 模型 ----------------

    private sealed class TestConfigException : Exception
    {
        public TestConfigException(string message) : base(message) { }
    }

    private sealed class CaseDef
    {
        public string Name = "";
        public string Widget = ".";
        public int? Columns;
        public int? Rows;
        public string Theme = "light";
        public double Scale = 1.0;
        public string? InstanceConfigJson;
        public string? FixturePath;
        public string? Now;
        public int ChannelTolerance = 8;
        public double MaxDiffPixelRatio = 0.002;
    }

    private sealed class CaseResult
    {
        public CaseDef Def = new();
        public bool Ok;
        public string Status = "failed"; // passed | failed | updated
        public bool EnvError;
        public bool MissingBaseline;
        public SnapshotStructureResult? Structure;
        public SnapshotPixelResult? Pixels;
        public string? StructureError;
        public string? PixelsError;
        public string? FailureSummary;
        public string? DiffImageRel;
        public string JsonSnapshotRel = "";
        public string PngSnapshotRel = "";
        public readonly List<LintIssue> Issues = new();
        public readonly List<string> DetailLines = new();
    }
}
