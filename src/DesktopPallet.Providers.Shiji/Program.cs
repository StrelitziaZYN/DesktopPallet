using DesktopPallet.ProviderProtocol;
using DesktopPallet.ProviderSdk;

namespace DesktopPallet.Providers.Shiji;

/// <summary>时记插件自带 provider 进程入口（与第三方 provider 同构）。</summary>
internal static class Program
{
    private static int Main(string[] args) => ProviderRunner.Run(args, static init => new ShijiProvider(init));
}
