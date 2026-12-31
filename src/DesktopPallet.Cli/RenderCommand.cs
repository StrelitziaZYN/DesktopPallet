using System.Globalization;
using System.Text;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Render;

namespace DesktopPallet.Cli;

/// <summary>
/// dp render（D1-04）：无头取帧 —— manifest → provider/引擎出帧 → DisplayList 文档，不创建宿主窗口。
/// 默认 stdout 输出渲染文档 JSON（逐字节可复现）；--out 写入文件；--json 走统一信封（data = 文档主体）。
/// 退出码：0 成功｜1 校验/渲染失败｜2 用法错误｜4 环境错误。
/// </summary>
internal static class RenderCommand
{
    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        bool json = false, live = false, verbose = false;
        string? source = null, outPath = null, fixture = null, instanceJson = null, providerHost = null, home = null, now = null;
        string theme = "light";
        int? columns = null, rows = null;
        double scale = 1.0;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            switch (a)
            {
                case "--json":
                    json = true;
                    continue;
                case "--live":
                    live = true;
                    continue;
                case "--verbose":
                    verbose = true;
                    continue;
                case "--out":
                    if (i + 1 >= args.Length) return Usage(stderr, json, "缺少参数值：--out <file>");
                    outPath = args[++i];
                    continue;
                case "--fixture":
                    if (i + 1 >= args.Length) return Usage(stderr, json, "缺少参数值：--fixture <file>");
                    fixture = args[++i];
                    continue;
                case "--provider-host":
                    if (i + 1 >= args.Length) return Usage(stderr, json, "缺少参数值：--provider-host <exe>");
                    providerHost = args[++i];
                    continue;
                case "--home":
                    if (i + 1 >= args.Length) return Usage(stderr, json, "缺少参数值：--home <dir>");
                    home = args[++i];
                    continue;
                case "--now":
                {
                    if (i + 1 >= args.Length) return Usage(stderr, json, "缺少参数值：--now <ISO8601>");
                    string v = args[++i].Trim();
                    try { now = HeadlessRenderer.NormalizeNow(v); }
                    catch (RenderArgumentException ex) { return Usage(stderr, json, ex.Message); }
                    continue;
                }
                case "--theme":
                {
                    if (i + 1 >= args.Length) return Usage(stderr, json, "缺少参数值：--theme light|dark");
                    string v = args[++i].Trim().ToLowerInvariant();
                    if (v != "light" && v != "dark")
                        return Usage(stderr, json, $"未知主题 '{args[i]}'（允许：light / dark）");
                    theme = v;
                    continue;
                }
                case "--scale":
                {
                    if (i + 1 >= args.Length) return Usage(stderr, json, "缺少参数值：--scale <number>");
                    string v = args[++i];
                    if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double sc)
                        || sc < HeadlessRenderer.MinScale || sc > HeadlessRenderer.MaxScale)
                        return Usage(stderr, json, $"--scale 需为 [{HeadlessRenderer.MinScale}, {HeadlessRenderer.MaxScale}] 内的数字：{v}");
                    scale = sc;
                    continue;
                }
                case "--size":
                {
                    if (i + 1 >= args.Length) return Usage(stderr, json, "缺少参数值：--size CxR");
                    string v = args[++i].Trim();
                    string[] parts = v.ToLowerInvariant().Split('x');
                    if (parts.Length != 2
                        || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int c)
                        || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int r))
                        return Usage(stderr, json, $"--size 格式应为 CxR（如 3x2）：{v}");
                    if (c < 1 || c > 12 || r < 1 || r > 16)
                        return Usage(stderr, json, $"--size 超出合法范围（列 1..12，行 1..16）：{v}");
                    columns = c;
                    rows = r;
                    continue;
                }
                case "--instance-config":
                {
                    if (i + 1 >= args.Length) return Usage(stderr, json, "缺少参数值：--instance-config <json|file>");
                    string v = args[++i].Trim();
                    if (v.StartsWith('{'))
                    {
                        instanceJson = v;
                    }
                    else
                    {
                        string p = v.StartsWith('@') ? v[1..] : v;
                        if (!File.Exists(p))
                            return Usage(stderr, json, $"--instance-config 文件不存在：{p}（或直接传入 JSON 对象）");
                        try { instanceJson = File.ReadAllText(p, Encoding.UTF8); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        { return Usage(stderr, json, $"--instance-config 读取失败：{ex.Message}"); }
                    }
                    continue;
                }
            }
            if (a.StartsWith('-')) return Usage(stderr, json, $"未知参数 '{a}'");
            if (source != null) return Usage(stderr, json, "render 只接受一个 manifest 路径参数");
            source = a;
        }

        if (string.IsNullOrWhiteSpace(source))
            return Usage(stderr, json, "用法：dp render <manifest.json | 组件目录 | .zip> [选项]");
        if (live && fixture != null)
            return Usage(stderr, json, "--live 与 --fixture 不能同时使用");
        bool pngOut = outPath != null && string.Equals(Path.GetExtension(outPath), ".png", StringComparison.OrdinalIgnoreCase);
        if (pngOut && json)
            return Usage(stderr, json, "--json 不能与 .png 输出同时使用（PNG 无信封结构）");

        var request = new RenderRequest
        {
            SourcePath = source,
            Columns = columns,
            Rows = rows,
            Theme = theme,
            Scale = scale,
            FixturePath = fixture,
            Live = live,
            InstanceConfigJson = instanceJson,
            ProviderHostPath = providerHost,
            HomeDirectory = home,
            Now = now,
            Log = verbose ? msg => stderr.WriteLine("[render] " + msg) : null,
        };

        RenderDocument doc;
        try
        {
            doc = HeadlessRenderer.Render(request);
        }
        catch (RenderArgumentException ex)
        {
            return Fail(stderr, json, source, "CLI002", ex.Message, Cli.ExitUsage);
        }
        catch (RenderValidationException ex)
        {
            if (json)
            {
                CliOutput.WriteEnvelope(Console.OpenStandardOutput(), "render", source, false, ex.Issues,
                    w => w.WriteNumber("errorCount", ex.Issues.Count));
            }
            else
            {
                stderr.WriteLine($"render failed: {source} ({ex.Issues.Count} error(s))");
                foreach (var issue in ex.Issues) CliOutput.HumanIssue(stderr, issue);
            }
            return Cli.ExitLintFailed;
        }
        catch (HeadlessRenderException ex)
        {
            return Fail(stderr, json, source, ex.Code, ex.Message,
                ex.Code == "CLI004" ? Cli.ExitEnv : Cli.ExitLintFailed);
        }

        int items = doc.Frame.Items?.Count ?? 0;

        // D1-05：--out *.png → 离屏光栅 PNG（DisplayList → D2D/DWrite → BGRA → PNG）
        if (pngOut)
        {
            byte[] png;
            try { png = RenderRasterizer.ToPng(doc); }
            catch (HeadlessRenderException ex)
            {
                return Fail(stderr, json, source, ex.Code, ex.Message,
                    ex.Code == "CLI004" ? Cli.ExitEnv : Cli.ExitLintFailed);
            }
            string fullPng = Path.GetFullPath(outPath!);
            string? pngDir = Path.GetDirectoryName(fullPng);
            if (!string.IsNullOrWhiteSpace(pngDir)) Directory.CreateDirectory(pngDir);
            File.WriteAllBytes(fullPng, png);
            stdout.WriteLine($"rendered {doc.Manifest.Id} {doc.Manifest.Version} ({doc.Manifest.Carrier}, {doc.FixtureMode}) : " +
                             $"{doc.DisplayList.Entries.Count} entries, {items} items, {doc.Viewport.Width}x{doc.Viewport.Height} px -> {fullPng} ({png.Length} bytes)");
            return Cli.ExitOk;
        }

        byte[] bytes = RenderDocumentJson.ToUtf8Bytes(doc);
        string? written = null;
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            string fullOut = Path.GetFullPath(outPath);
            string? dir = Path.GetDirectoryName(fullOut);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(fullOut, bytes);
            written = fullOut;
        }

        string summary = $"rendered {doc.Manifest.Id} {doc.Manifest.Version} ({doc.Manifest.Carrier}, {doc.FixtureMode}) : " +
                         $"{doc.DisplayList.Entries.Count} entries, {items} items, {doc.DisplayList.Columns}x{doc.DisplayList.Rows} -> {written ?? "stdout"}";

        if (json)
        {
            CliOutput.WriteEnvelope(Console.OpenStandardOutput(), "render", source, true, Array.Empty<LintIssue>(),
                w => RenderDocumentJson.WriteBody(w, doc));
            stderr.WriteLine(summary);
        }
        else if (written != null)
        {
            stdout.WriteLine(summary);
        }
        else
        {
            var raw = Console.OpenStandardOutput();
            raw.Write(bytes, 0, bytes.Length);
            raw.Flush();
            stderr.WriteLine(summary);
        }
        return Cli.ExitOk;
    }

    private static int Usage(TextWriter stderr, bool json, string message)
        => Cli.Usage(stderr, json, "render", message + "（用法：dp render <manifest.json | 组件目录 | .zip> [--size CxR] [--theme light|dark] [--scale S] [--fixture <file> | --live] [--now <ISO8601>] [--instance-config <json|file>] [--provider-host <exe>] [--home <dir>] [--out <file.json|file.png>] [--json] [--verbose]）");

    private static int Fail(TextWriter stderr, bool json, string subject, string code, string message, int exitCode)
    {
        var issue = new LintIssue { Code = code, Severity = "error", Message = message, Hint = LintIssueCatalog.HintOf(code) };
        if (json)
            CliOutput.WriteEnvelope(Console.OpenStandardOutput(), "render", subject, false, new[] { issue });
        else
            stderr.WriteLine($"render failed: {message}");
        return exitCode;
    }
}
