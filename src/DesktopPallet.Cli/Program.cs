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
                case "version":
                case "--version":
                    stdout.WriteLine("dp 0.6.1 (DesktopPallet CLI, manifest spec v3.1, ABI v" + WidgetAbi.Version + ")");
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
        w.WriteLine("  dp version");
        w.WriteLine();
        w.WriteLine("输出约定：--json 时 stdout 输出统一信封 { schemaVersion, ok, command, subject, issues[], data{}}；");
        w.WriteLine("人类可读信息写 stderr。退出码：0 成功｜1 校验/测试失败｜2 用法错误｜4 环境错误。");
        w.WriteLine();
        w.WriteLine("错误码含义见 docs/errors.md；字段速查见 docs/spec-fields.md。");
    }
}
