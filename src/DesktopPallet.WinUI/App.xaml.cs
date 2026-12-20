using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace DesktopPallet.WinUI;

public partial class App : Application
{
    private AppHost? _host;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            AppLog.Write("unhandled: " + e.Exception);
            // NativeAOT 下 CsWinRT 会把系统组件内部的 RoOriginateError（ClassFactory 无法供应请求的类 /
            // Windows.ApplicationModel.LimitedAccessFeatures）作为异常上抛，JIT 版本只是调试器诊断且不影响运行。
            if (e.Exception is COMException com && (uint)com.HResult == 0x80040111
                && e.Exception.ToString().Contains("LimitedAccessFeatures", StringComparison.Ordinal))
            {
                e.Handled = true;
            }
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _host = new AppHost();
        _host.Start(Environment.GetCommandLineArgs().Skip(1).ToArray());
    }
}
