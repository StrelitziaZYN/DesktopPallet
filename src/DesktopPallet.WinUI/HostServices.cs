using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.Host.Native;

namespace DesktopPallet.WinUI;

/// <summary>宿主服务装配（能力授予口径与 V2.0 一致）。</summary>
internal static class HostServices
{
    public static string ExePath =>
        Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "DesktopPallet.exe");

    /// <summary>
    /// 构造组件注册表。宿主能力按 capability-gate 原则授予：
    /// 渲染/交互/定时/主题/度量/系统/性能默认授予；敏感能力（File/Shell/FileOps）仅当 manifest 显式声明才授予；
    /// Network/Canvas 不授予。
    /// </summary>
    public static WidgetRegistry CreateRegistry()
    {
        uint dpi = Win32.GetDpiForSystem();
        if (dpi == 0) dpi = 96;
        var hostContext = new WidgetHostContext
        {
            AbiVersion = WidgetAbi.Version,
            DataDirectory = ConfigPaths.RootDirectory,
            Theme = ThemeModes.System,
            DpiScale = dpi / 96.0,
            GrantedCapabilities = WidgetCapability.Render
                                  | WidgetCapability.Interact
                                  | WidgetCapability.Timer
                                  | WidgetCapability.DesktopMetrics
                                  | WidgetCapability.Theme
                                  | WidgetCapability.LocalStorage
                                  | WidgetCapability.System
                                  | WidgetCapability.Performance
                                  | WidgetCapability.File
                                  | WidgetCapability.Shell
                                  | WidgetCapability.FileOps,
        };
        return new WidgetRegistry(ConfigPaths.RootDirectory, hostContext, msg => AppLog.Write(msg));
    }
}
