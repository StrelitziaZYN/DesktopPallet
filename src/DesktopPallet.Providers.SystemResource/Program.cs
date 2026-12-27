using DesktopPallet.ProviderProtocol;
using DesktopPallet.ProviderSdk;

namespace DesktopPallet.Providers.SystemResource;

/// <summary>
/// 系统资源插件自带 provider 进程入口：与第三方 provider 使用同一套 SDK/管道协议，
/// 宿主仅按 manifest.provider 启动它并转发 IWidgetProvider 调用。
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        try
        {
            ProviderRunner.Run(args, static init => new SystemResourceProvider(init));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }
}
