using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.ProviderProtocol;
using DesktopPallet.ProviderSdk;

namespace DesktopPallet.ProviderHost;

/// <summary>
/// provider-host 共享运行时底座（方案 A）入口：与 native provider 走同一条管道协议，
/// 唯一增量是 --module &lt;id&gt; 指派具体业务模块（ModuleRegistry 分派，不做按 pluginId 的能力 switch）。
/// 宿主经 --pipe / --host-pid / --module 拉起本进程，其余行为与 provider.exe 完全一致。
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        if (TryParseValue(args, "--module", out string moduleId))
        {
            if (!ModuleRegistry.TryGet(moduleId, out var descriptor))
            {
                Console.Error.WriteLine($"provider-host: unknown module '{moduleId}'");
                return 2;
            }
            ProviderRunner.Run(args, descriptor.Factory);
            return 0;
        }

        // 开发/诊断形态：无 --module 时打印已注册模块与版本，便于宿主与工具探测。
        Console.WriteLine($"provider-host runtime {RuntimeVersion}");
        foreach (var m in ModuleRegistry.All) Console.WriteLine($"  module {m.Id}");
        return 0;
    }

    /// <summary>provider-host 运行时版本（三段式），与 manifest.provider.minRuntimeVersion 比对；唯一来源见 ProviderHostContract。</summary>
    public const string RuntimeVersion = ProviderHostContract.RuntimeVersion;

    private static bool TryParseValue(string[] args, string flag, out string value)
    {
        value = "";
        for (int i = 0; i + 1 < args.Length; i++)
        {
            if (args[i] == flag)
            {
                value = args[i + 1];
                return true;
            }
        }
        return false;
    }
}
