using System.Security.Cryptography;
using System.Text.Json;
using DesktopPallet.Core.Widgets;

namespace DesktopPallet.Cli;

internal static class LintCommand
{
    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        bool json = false;
        string? path = null;
        foreach (var a in args)
        {
            if (a == "--json") { json = true; continue; }
            if (a.StartsWith('-')) { return Cli.Usage(stderr, json, "lint", $"未知参数 '{a}'"); }
            if (path != null) { return Cli.Usage(stderr, json, "lint", "lint 只接受一个路径参数"); }
            path = a;
        }
        if (string.IsNullOrWhiteSpace(path)) return Cli.Usage(stderr, json, "lint", "用法：dp lint <manifest.json | 组件目录 | .zip> [--json]");

        var issues = WidgetSpecLinter.LintPathIssues(path, out var subject);
        bool ok = issues.Count == 0;
        if (json)
        {
            CliOutput.WriteEnvelope(Console.OpenStandardOutput(), "lint", subject, ok, issues,
                w => w.WriteNumber("errorCount", issues.Count));
        }
        else if (ok)
        {
            stdout.WriteLine($"lint ok: {subject}");
        }
        else
        {
            stderr.WriteLine($"lint failed: {subject} ({issues.Count} error(s))");
            foreach (var i in issues) CliOutput.HumanIssue(stderr, i);
        }
        return ok ? Cli.ExitOk : Cli.ExitLintFailed;
    }
}

internal static class PackCommand
{
    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        bool json = false;
        string dir = "", outPath = "";
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a == "--json") { json = true; continue; }
            if (a == "--dir" && i + 1 < args.Length) { dir = args[++i]; continue; }
            if (a == "--out" && i + 1 < args.Length) { outPath = args[++i]; continue; }
            return Cli.Usage(stderr, json, "pack", $"未知参数 '{a}'");
        }
        if (dir.Length == 0 || outPath.Length == 0)
            return Cli.Usage(stderr, json, "pack", "用法：dp pack --dir <组件目录> --out <x.zip> [--json]");

        // 统一从路径入口 lint：目录缺 manifest 时同样给出 DP701 结构化错误。
        var issues = WidgetSpecLinter.LintPathIssues(dir, out var subject);
        if (issues.Count > 0)
        {
            if (json) CliOutput.WriteEnvelope(Console.OpenStandardOutput(), "pack", subject, false, issues, w => w.WriteNumber("errorCount", issues.Count));
            else
            {
                stderr.WriteLine($"lint failed for {subject} ({issues.Count} error(s)):");
                foreach (var i in issues) CliOutput.HumanIssue(stderr, i);
            }
            return Cli.ExitLintFailed;
        }

        var manifestPath = Path.Combine(dir, "manifest.json");
        var manifest = JsonSerializer.Deserialize(File.ReadAllText(manifestPath), PackageJsonContext.Default.WidgetPackageManifest)
            ?? throw new InvalidDataException("manifest.json invalid");
        WidgetPackageReader.Pack(dir, manifest, outPath, null);

        long bytes = new FileInfo(outPath).Length;
        string sha256;
        using (var fs = File.OpenRead(outPath))
            sha256 = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
        string providerKind = string.IsNullOrWhiteSpace(manifest.Provider?.Kind) ? "declarative" : manifest.Provider!.Kind!.Trim().ToLowerInvariant();

        if (json)
        {
            CliOutput.WriteEnvelope(Console.OpenStandardOutput(), "pack", dir, true, Array.Empty<LintIssue>(), w =>
            {
                w.WriteString("id", manifest.Id);
                w.WriteString("version", manifest.Version);
                w.WriteString("providerKind", providerKind);
                w.WriteString("output", Path.GetFullPath(outPath));
                w.WriteNumber("bytes", bytes);
                w.WriteString("sha256", sha256);
            });
        }
        else
        {
            stdout.WriteLine($"packed {manifest.Id} {manifest.Version} -> {outPath} ({bytes} bytes, {providerKind})");
        }
        return Cli.ExitOk;
    }
}
