using System.Text.Json;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.ProviderProtocol;
using DesktopPallet.ProviderSdk;
using DesktopPallet.ProviderHost.Pages;
using DesktopPallet.Providers.Clipboard;
using DesktopPallet.Providers.FocusTimer;
using DesktopPallet.Providers.FolderTray;
using DesktopPallet.Providers.MediaControl;
using DesktopPallet.Providers.Notes;
using DesktopPallet.Providers.Shiji;
using DesktopPallet.Providers.SystemResource;

namespace DesktopPallet.ProviderHost;

/// <summary>
/// 官方 provider 业务模块注册表（方案 A）：
/// 只有 Id + 工厂映射，没有任何按 pluginId 的能力分支；新增官方模块只增注册项。
/// ID 与官方 widget 清单中的模块标识一一对应，宿主只按该 id 指派（→ --module &lt;id&gt;）。
/// </summary>
internal static class ModuleRegistry
{
    private static readonly ModuleDescriptor[] Modules =
    {
        new("dp.media-control", static init => new MediaControlProvider(init)),
        new("dp.folder-tray", static init => new FolderTrayProvider(init)),
        new("sample.system-resource", static init => new SystemResourceProvider(init)),
        new("dp.clipboard", static init => new ClipboardProvider(init)),
        new("dp.focus-timer", static init => new FocusTimerProvider(init)),
        new("dp.notes", static init => new NotesProvider(init)),
        new("dp.shiji", static init => new ShijiProvider(init)),
        // 设置页插件（manifest.kind = settings、tab = "config"，module 载体）：组件管理 / 主题管理 / 关于。
        // 页面内容与交互全部在模块内，宿主设置对话框只提供标签组与通用输入转发。
        new("dp.page.widgets", static init => new WidgetsPageProvider(init)),
        new("dp.page.theme", static init => new ThemePageProvider(init)),
        new("dp.page.about", static init => new AboutPageProvider(init)),
        // 通用声明式承载：manifest 未声明 provider（或 kind=declarative）的插件由引擎按清单直接出帧，
        // 与带业务模块的插件走同一条进程外管道；宿主不再保留引擎副本。
        new(ProviderHostContract.DeclarativeModuleId, static init => new DeclarativeFrameEngine(
            JsonSerializer.Deserialize(init.Manifest, PackageJsonContext.Default.WidgetPackageManifest)
                ?? throw new InvalidOperationException("invalid manifest"),
            string.IsNullOrWhiteSpace(init.Instance)
                ? null
                : JsonSerializer.Deserialize(init.Instance, SdkJsonContext.Default.WidgetInstanceConfig))),
    };

    public static IReadOnlyList<ModuleDescriptor> All => Modules;

    public static bool TryGet(string moduleId, out ModuleDescriptor descriptor)
    {
        foreach (var m in Modules)
        {
            if (string.Equals(m.Id, moduleId, StringComparison.OrdinalIgnoreCase))
            {
                descriptor = m;
                return true;
            }
        }
        descriptor = null!;
        return false;
    }
}
