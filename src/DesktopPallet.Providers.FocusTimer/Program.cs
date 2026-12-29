using DesktopPallet.ProviderProtocol;
using DesktopPallet.ProviderSdk;

namespace DesktopPallet.Providers.FocusTimer;

/// <summary>番茄钟插件自带 provider 进程入口（与第三方 provider 同一套 SDK / 管道协议）。</summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        try
        {
            ProviderRunner.Run(args, static init => new FocusTimerProvider(init));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }
}
