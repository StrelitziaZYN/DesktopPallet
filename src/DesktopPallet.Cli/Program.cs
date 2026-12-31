using System.Text;
using DesktopPallet.Core.Widgets;

namespace DesktopPallet.Cli;

internal static class Cli
{
    public const int ExitOk = 0;
    public const int ExitLintFailed = 1;
    public const int ExitUsage = 2;
    public const int ExitEnv = 4;

    public static int Usage(TextWriter stderr, bool json, string command, string message)
    {
        if (json)
            CliOutput.WriteEnvelope(Console.OpenStandardOutput(), command, "", false,
                new[] { new LintIssue { Code = "CLI002", Severity = "error", Message = message } });
        else
            stderr.WriteLine(message);
        return ExitUsage;
    }
}

internal static class Program
{
    private static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        var stdout = Console.Out;
        var stderr = Console.Error;

        if (args.Length == 0 || args[0] == "-h" || args[0] == "--help" || args[0] == "help")
        {
            PrintHelp(stdout);
            return args.Length == 0 ? Cli.ExitUsage : Cli.ExitOk;
        }

        string command = args[0];
        var rest = args.Skip(1).ToArray();
        try
        {
            switch (command)
            {
                case "lint":
                    return LintCommand.Run(rest, stdout, stderr);
                case "pack":
                    return PackCommand.Run(rest, stdout, stderr);
                case "render":
                    return RenderCommand.Run(rest, stdout, stderr);
                case "test":
                    return TestCommand.Run(rest, stdout, stderr);
                case "version":
                case "--version":
                    stdout.WriteLine("dp 0.6.0 (DesktopPallet CLI, manifest spec v2.5, ABI v" + WidgetAbi.Version + ")");
                    return Cli.ExitOk;
                default:
                    return Cli.Usage(stderr, rest.Contains("--json"), command, $"未知命令 '{command}'（运行 dp --help 查看用法）");
            }
        }
        catch (Exception ex)
        {
            if (rest.Contains("--json"))
                CliOutput.WriteEnvelope(Console.OpenStandardOutput(), command, "", false,
                    new[] { new LintIssue { Code = "CLI004", Severity = "error", Message = ex.Message } });
            else
                stderr.WriteLine($"dp {command}: {ex.Message}");
            return Cli.ExitEnv;
        }
    }

    private static void PrintHelp(TextWriter w)
    {
        w.WriteLine("dp — DesktopPallet 组件开发命令行（独立于常驻宿主）");
        w.WriteLine();
        w.WriteLine("用法：");
        w.WriteLine("  dp lint <manifest.json | 组件目录 | .zip> [--json]");
        w.WriteLine("  dp pack --dir <组件目录> --out <x.zip> [--json]");
        w.WriteLine("  dp render <manifest.json | 组件目录 | .zip> [--size CxR] [--theme light|dark] [--scale S]");
        w.WriteLine("            [--fixture <file> | --live] [--now <ISO8601>] [--instance-config <json|file>]");
        w.WriteLine("            [--provider-host <exe>] [--home <dir>] [--out <file.json|file.png>] [--json] [--verbose]");
        w.WriteLine("  dp test [<dir | cases.json>] [--update] [--case <name>] [--json] [--verbose]");
        w.WriteLine("  dp version");
        w.WriteLine();
        w.WriteLine("dp render：无头取帧（不创建宿主窗口）。manifest → provider/引擎出帧 → DisplayList 渲染文档；");
        w.WriteLine("  默认将渲染文档 JSON 写到 stdout，--out 写入文件（--out *.png 输出离屏光栅 PNG），--json 走统一信封。");
        w.WriteLine("  默认 offline 模式使用空夹具（不读真实桌面/媒体/性能/剪贴板）；--fixture 指定夹具，--live 读真实数据。");
        w.WriteLine("  默认固定时钟 2026-01-02T12:00:00+08:00（--now 覆盖；--live 未指定 --now 用真实时间）。");
        w.WriteLine("  module 载体会自动探测 provider-host.exe（或用 --provider-host 指定）；每次运行使用临时隔离 home。");
        w.WriteLine();
        w.WriteLine("dp test：快照回归。读取 <dir>/preview/cases.json（或 <dir>/cases.json），逐用例无头渲染并");
        w.WriteLine("  比对基线 __snapshots__/<case>.json（渲染文档结构/几何）与 <case>.png（像素容差 + 差异图 <case>.diff.png）；");
        w.WriteLine("  --update 重写基线；--case 仅跑指定用例。用例字段见 docs/SNAPSHOT_TESTING.md。");
        w.WriteLine();
        w.WriteLine("输出约定：--json 时 stdout 输出统一信封 { schemaVersion, ok, command, subject, issues[], data{}}；");
        w.WriteLine("人类可读信息写 stderr。退出码：0 成功｜1 校验/测试失败｜2 用法错误｜4 环境错误。");
        w.WriteLine();
        w.WriteLine("错误码含义见 docs/errors.md；字段速查见 docs/spec-fields.md。");
    }
}
