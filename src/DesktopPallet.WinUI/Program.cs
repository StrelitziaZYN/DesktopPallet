using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace DesktopPallet.WinUI;

/// <summary>进程入口：`--host &lt;pipeName&gt;` 时作为 QuickJS 脚本宿主子进程运行；其它情况启动 WinUI 3 托盘宿主。</summary>
public static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length >= 2 && string.Equals(args[0], "--host", StringComparison.Ordinal))
        {
            return DesktopPallet.Host.Framework.ScriptHostRunner.Run(args);
        }

        // 纯 CLI 模式（打包/清理/列出组件/启动助手、桌面切换诊断）不初始化 WinUI
        if (args.Length >= 1)
        {
            var cli = CliModes.TryRun(args);
            if (cli.HasValue) return cli.Value;
        }

        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            new App();
        });
        return 0;
    }
}
