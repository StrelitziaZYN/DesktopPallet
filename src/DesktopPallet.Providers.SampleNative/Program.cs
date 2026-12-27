using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.ProviderProtocol;
using DesktopPallet.ProviderSdk;

namespace SampleNativeProvider;

/// <summary>
/// 第三方 native provider 最小示例（不作为主线代码编译进仓库解决方案，仅随样例模板说明协议）。
/// 实现 IWidgetProvider 后由 ProviderRunner 托管管道服务端，宿主按 manifest.provider 启动该进程。
/// </summary>
internal sealed class SampleNativeProvider : IWidgetProvider
{
    public string Kind => "native";

    public WidgetFrame GetFrame(ProviderContext ctx) => new()
    {
        Title = "原生 provider 样例",
        Icon = "sample",
        Sequence = ctx.Columns,
        Items = { new WidgetFrameItem { Text = "Hello from native provider", Icon = "sample" } },
    };

    public WidgetResult Invoke(string command) => new() { Handled = true };
    public void OnTick() { }
    public string GetConfig() => "{}";
}

internal static class Program
{
    private static int Main(string[] args)
    {
        ProviderRunner.Run(args, static _ => new SampleNativeProvider());
        return 0;
    }
}
